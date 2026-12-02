using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dalamud.Plugin;

namespace MuseStatusExporter;

/// <summary>
/// Applies plugin configuration files delivered by Muse (the "config
/// downlink", since v1.8.0). The uploader drops request envelopes into the
/// "config-inbox" folder inside this plugin's config directory; each
/// envelope names a target file under the pluginConfigs folder (relative
/// path), the full replacement content (base64) and, optionally, the
/// SHA-256 of the file as Muse last saw it.
///
/// Safety model:
/// - Targets are confined to the pluginConfigs folder, must be .json and
///   must not point into this plugin's own folder.
/// - When an expected hash is given and the current file differs, the
///   request is aborted ("aborted-stale") instead of overwriting changes
///   made locally after Muse's snapshot.
/// - The current file is backed up under "config-backups" before writing
///   (backups older than 30 days are purged).
/// - When the target plugin is currently loaded and a reload is requested,
///   the plugin is disabled via /xldisableplugin, the file is replaced,
///   and the plugin is re-enabled via /xlenableplugin, so the new config
///   takes effect immediately. A plugin that is not loaded is never
///   enabled as a side effect; its new config applies on next load.
/// - Every request produces an entry in "ffxiv-config-results.json"
///   (uploaded by the uploader) so Muse can confirm the outcome.
///
/// Character-scoped overrides (v1.30.0): an envelope that also names a
/// character (CharacterName + WorldName) does not replace the file right
/// away. It registers an override: while that character is logged in on
/// this client, the target file holds the override content; while any
/// other character is logged in, it holds the "base" content (the file
/// as it was when the first override for that target was registered).
/// Swaps run through the same disable / write / enable job as a normal
/// apply, are only performed away from a known state (the base or one of
/// the registered overrides for the target), and are deferred while the
/// player is in combat or zoning. An envelope with
/// ClearCharacterOverride removes the override again.
/// </summary>
internal sealed class ConfigSyncProcessor
{
    private const int MaxResultEntries = 100;
    private const int RetentionDays = 30;
    private static readonly TimeSpan UnloadTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PostUnloadGraceTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EnableSettleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan CharacterStableDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string configDirectory;
    private readonly string pluginConfigsRoot;
    private readonly string inboxDirectory;
    private readonly string doneDirectory;
    private readonly string backupRoot;
    private readonly string resultsPath;
    private readonly string overridesPath;
    private readonly Func<(string? CharacterName, string? WorldName, bool IsBusy)>? characterProvider;

    private bool initialized;
    private ConfigResultsFile? results;
    private ActiveJob? activeJob;
    private ConfigOverridesFile? overrides;
    private DateTime overridesFileWriteUtc = DateTime.MinValue;
    private string? pendingCharacterKey;
    private DateTime pendingCharacterSinceUtc = DateTime.MinValue;
    private string? evaluatedCharacterKey;
    private readonly Queue<PendingSwap> pendingSwaps = new();

    public ConfigSyncProcessor(string configDirectory,
        Func<(string? CharacterName, string? WorldName, bool IsBusy)>? characterProvider = null)
    {
        this.configDirectory = configDirectory;
        pluginConfigsRoot = Directory.GetParent(configDirectory)?.FullName ?? configDirectory;
        inboxDirectory = Path.Combine(configDirectory, "config-inbox");
        doneDirectory = Path.Combine(inboxDirectory, "done");
        backupRoot = Path.Combine(configDirectory, "config-backups");
        resultsPath = Path.Combine(configDirectory, "ffxiv-config-results.json");
        overridesPath = Path.Combine(configDirectory, "config-character-overrides.json");
        this.characterProvider = characterProvider;
    }

    /// <summary>Short human-readable state for the /mstatus config subcommand.</summary>
    public string DescribeState()
    {
        EnsureInitialized();
        var pending = 0;
        try
        {
            if (Directory.Exists(inboxDirectory))
                pending = Directory.GetFiles(inboxDirectory, "*.json").Length;
        }
        catch
        {
            // Non-fatal: the count is informational only.
        }

        var last = results?.Results.Count > 0 ? results.Results[^1] : null;
        var lastText = last == null
            ? "no results yet"
            : $"{last.Status}: {last.Target} ({last.At})";
        LoadOverrides();
        var overrideCount = overrides?.Overrides.Count ?? 0;
        return $"inbox {pending} pending; character overrides: {overrideCount}; last result: {lastText}";
    }

    /// <summary>Advances the request queue. Called about once a second.</summary>
    public void Tick()
    {
        try
        {
            EnsureInitialized();

            if (activeJob != null)
            {
                AdvanceJob(activeJob);
                return;
            }

            var next = FindNextEnvelope();
            if (next != null)
            {
                StartJob(next);
                return;
            }

            if (pendingSwaps.Count > 0)
            {
                StartSwapJob(pendingSwaps.Dequeue());
                return;
            }

            EvaluateCharacterOverrides();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Config sync tick failed.");
        }
    }

    // ------------------------------------------------------------------
    // Initialization / startup sweep
    // ------------------------------------------------------------------

    private void EnsureInitialized()
    {
        if (initialized)
            return;
        initialized = true;

        Directory.CreateDirectory(inboxDirectory);
        Directory.CreateDirectory(doneDirectory);
        Directory.CreateDirectory(backupRoot);
        LoadResults();

        // Any entry still marked "processing" belongs to a run that was
        // cut short (game closed / plugin reloaded mid-apply). Finalize it
        // as interrupted instead of silently retrying: the target file may
        // or may not have been replaced, so a human/Muse check is safer.
        var dirty = false;
        foreach (var entry in results!.Results)
        {
            if (entry.Status == "processing")
            {
                entry.Status = "interrupted";
                entry.Detail = "The game or plugin stopped while this request was being applied. "
                    + "Check the target config before re-sending the request.";
                entry.At = DateTimeOffset.Now.ToString("o");
                dirty = true;
            }
        }
        if (dirty)
            SaveResults();

        // Envelopes whose request already has a final result are duplicate
        // deliveries; file them away without applying again.
        try
        {
            foreach (var path in Directory.GetFiles(inboxDirectory, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                var existing = results.Results.FirstOrDefault(r => r.Id == id);
                if (existing != null && existing.Status != "processing")
                    MoveToDone(path);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Config sync startup sweep failed.");
        }

        PurgeOldFiles(backupRoot);
        PurgeOldFiles(doneDirectory);
    }

    private void PurgeOldFiles(string root)
    {
        try
        {
            if (!Directory.Exists(root))
                return;
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to purge old config sync files under {Root}.", root);
        }
    }

    // ------------------------------------------------------------------
    // Results bookkeeping
    // ------------------------------------------------------------------

    private void LoadResults()
    {
        try
        {
            if (File.Exists(resultsPath))
                results = JsonSerializer.Deserialize<ConfigResultsFile>(File.ReadAllText(resultsPath));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to load the config results file; starting fresh.");
        }

        results ??= new ConfigResultsFile();
    }

    private void SaveResults()
    {
        if (results == null)
            return;

        results.UpdatedAt = DateTimeOffset.Now.ToString("o");
        if (results.Results.Count > MaxResultEntries)
            results.Results.RemoveRange(0, results.Results.Count - MaxResultEntries);

        var json = JsonSerializer.Serialize(results, JsonOptions);
        var tmpPath = resultsPath + ".tmp";
        File.WriteAllText(tmpPath, json);
        if (File.Exists(resultsPath))
            File.Replace(tmpPath, resultsPath, null);
        else
            File.Move(tmpPath, resultsPath);
    }

    private ConfigResultEntry UpsertResult(string id, string target, string? pluginName,
        string status, string detail)
    {
        var entry = results!.Results.FirstOrDefault(r => r.Id == id);
        if (entry == null)
        {
            entry = new ConfigResultEntry { Id = id };
            results.Results.Add(entry);
        }

        entry.Target = target;
        entry.PluginName = pluginName;
        entry.Status = status;
        entry.Detail = detail;
        entry.At = DateTimeOffset.Now.ToString("o");
        SaveResults();
        return entry;
    }

    // ------------------------------------------------------------------
    // Job lifecycle
    // ------------------------------------------------------------------

    private string? FindNextEnvelope()
    {
        if (!Directory.Exists(inboxDirectory))
            return null;

        foreach (var path in Directory.GetFiles(inboxDirectory, "*.json").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (results!.Results.All(r => r.Id != id))
                return path;
        }

        return null;
    }

    private void StartJob(string inboxPath)
    {
        ConfigRequestEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ConfigRequestEnvelope>(File.ReadAllText(inboxPath));
        }
        catch (Exception ex)
        {
            var fallbackId = Path.GetFileNameWithoutExtension(inboxPath);
            UpsertResult(fallbackId, string.Empty, null, "failed",
                $"The request envelope could not be parsed: {ex.Message}");
            MoveToDone(inboxPath);
            return;
        }

        if (envelope == null || !IsValidId(envelope.Id))
        {
            var fallbackId = Path.GetFileNameWithoutExtension(inboxPath);
            UpsertResult(fallbackId, envelope?.Target ?? string.Empty, envelope?.PluginName,
                "failed", "The request envelope has no valid Id.");
            MoveToDone(inboxPath);
            return;
        }

        UpsertResult(envelope.Id, envelope.Target ?? string.Empty, envelope.PluginName,
            "processing", "Applying.");

        // Character-scoped requests register (or clear) an override
        // instead of replacing the file immediately (v1.30.0).
        if (envelope.ClearCharacterOverride
            || !string.IsNullOrWhiteSpace(envelope.CharacterName)
            || !string.IsNullOrWhiteSpace(envelope.WorldName))
        {
            HandleCharacterOverrideRequest(envelope, inboxPath);
            return;
        }

        try
        {
            var targetPath = ResolveTargetPath(envelope.Target, out var targetError);
            if (targetPath == null)
            {
                FinalizeJob(envelope, inboxPath, "failed", targetError);
                return;
            }

            byte[] contentBytes;
            try
            {
                contentBytes = Convert.FromBase64String(envelope.ContentBase64 ?? string.Empty);
            }
            catch (Exception ex)
            {
                FinalizeJob(envelope, inboxPath, "failed", $"ContentBase64 is invalid: {ex.Message}");
                return;
            }

            try
            {
                using var _ = JsonDocument.Parse(contentBytes);
            }
            catch (Exception ex)
            {
                FinalizeJob(envelope, inboxPath, "failed", $"The replacement content is not valid JSON: {ex.Message}");
                return;
            }

            // Stale-baseline guard: never overwrite a file that changed
            // locally after Muse's snapshot.
            var targetExists = File.Exists(targetPath);
            if (!string.IsNullOrWhiteSpace(envelope.ExpectedSha256))
            {
                if (!targetExists)
                {
                    FinalizeJob(envelope, inboxPath, "aborted-stale",
                        "The target file no longer exists, but the request expected an existing file.");
                    return;
                }

                var currentHash = Sha256Hex(File.ReadAllBytes(targetPath));
                if (!currentHash.Equals(envelope.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    FinalizeJob(envelope, inboxPath, "aborted-stale",
                        "The target file changed after Muse's snapshot (hash mismatch); nothing was overwritten.");
                    return;
                }
            }

            if (targetExists)
                BackupCurrentFile(envelope.Target ?? string.Empty, targetPath);

            var job = new ActiveJob
            {
                Envelope = envelope,
                InboxPath = inboxPath,
                TargetPath = targetPath,
                ContentBytes = contentBytes,
                WrittenSha256 = Sha256Hex(contentBytes),
            };

            // Decide whether a live reload applies. Only a plugin that is
            // loaded right now is cycled; a plugin that is not loaded keeps
            // its state and simply reads the new file on its next load.
            job.MatchedPlugin = FindTargetPlugin(envelope);
            if (job.MatchedPlugin != null
                && job.MatchedPlugin.InternalName.Equals("MuseStatusExporter", StringComparison.OrdinalIgnoreCase))
            {
                FinalizeJob(envelope, inboxPath, "failed",
                    "Refusing to reload Muse Status Exporter itself.");
                return;
            }

            job.ReloadLive = envelope.Reload && job.MatchedPlugin is { IsLoaded: true };
            job.Step = job.ReloadLive ? JobStep.Disable : JobStep.Write;
            job.StepReadyUtc = DateTime.UtcNow;
            activeJob = job;
        }
        catch (Exception ex)
        {
            FinalizeJob(envelope, inboxPath, "failed", $"Unexpected error before applying: {ex.Message}");
        }
    }

    private void AdvanceJob(ActiveJob job)
    {
        if (DateTime.UtcNow < job.StepReadyUtc)
            return;

        try
        {
            switch (job.Step)
            {
                case JobStep.Disable:
                    job.DisableDispatched = Plugin.CommandManager.ProcessCommand(
                        $"/xldisableplugin \"{job.MatchedPlugin!.Name}\"");
                    Plugin.Log.Info("Config sync {Id}: disable dispatched for {Plugin} (result {Result}).",
                        job.Envelope.Id, job.MatchedPlugin.Name, job.DisableDispatched);
                    job.DisableStartedUtc = DateTime.UtcNow;
                    job.Step = JobStep.WaitUnload;
                    job.StepReadyUtc = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                    break;

                case JobStep.WaitUnload:
                {
                    // Do not write on a fixed timer: a large plugin can
                    // still be unloading (and saving its config on dispose)
                    // for a long time after the disable command. Wait until
                    // it actually reports unloaded, so its own save lands
                    // before the replacement write instead of reverting it.
                    var current = FindPlugin(job.MatchedPlugin!.InternalName, null);
                    if (current is { IsLoaded: true })
                    {
                        if (DateTime.UtcNow - job.DisableStartedUtc < UnloadTimeout)
                        {
                            job.StepReadyUtc = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                            return;
                        }

                        FinalizeJob(job.Envelope, job.InboxPath, "failed",
                            $"The plugin did not unload within {UnloadTimeout.TotalSeconds:0}s "
                            + "after the disable command; nothing was changed.");
                        activeJob = null;
                        break;
                    }

                    Plugin.Log.Info("Config sync {Id}: {Plugin} reported unloaded.",
                        job.Envelope.Id, job.MatchedPlugin.Name);
                    job.Step = JobStep.Write;
                    job.StepReadyUtc = DateTime.UtcNow + PostUnloadGraceTime;
                    break;
                }

                case JobStep.Write:
                {
                    var directory = Path.GetDirectoryName(job.TargetPath);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);
                    var tmpPath = job.TargetPath + ".muse-tmp";
                    File.WriteAllBytes(tmpPath, job.ContentBytes);
                    if (File.Exists(job.TargetPath))
                        File.Replace(tmpPath, job.TargetPath, null);
                    else
                        File.Move(tmpPath, job.TargetPath);
                    job.Step = job.ReloadLive ? JobStep.Enable : JobStep.Verify;
                    job.StepReadyUtc = DateTime.UtcNow;
                    break;
                }

                case JobStep.Enable:
                    job.EnableDispatched = Plugin.CommandManager.ProcessCommand(
                        $"/xlenableplugin \"{job.MatchedPlugin!.Name}\"");
                    Plugin.Log.Info("Config sync {Id}: enable dispatched for {Plugin} (result {Result}).",
                        job.Envelope.Id, job.MatchedPlugin.Name, job.EnableDispatched);
                    job.Step = JobStep.Verify;
                    job.VerifyStartedUtc = DateTime.UtcNow;
                    job.StepReadyUtc = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                    break;

                case JobStep.Verify:
                {
                    // Give a re-enabled plugin time to come back before
                    // judging the outcome.
                    if (job.ReloadLive && job.MatchedPlugin != null)
                    {
                        var current = FindPlugin(job.MatchedPlugin.InternalName, null);
                        if (current is { IsLoaded: false }
                            && DateTime.UtcNow - job.VerifyStartedUtc < EnableSettleTimeout)
                        {
                            job.StepReadyUtc = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                            return;
                        }

                        job.PluginLoadedAfter = current?.IsLoaded ?? false;
                    }

                    VerifyAndFinalize(job);
                    activeJob = null;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            FinalizeJob(job.Envelope, job.InboxPath, "failed", $"Failed while applying: {ex.Message}");
            activeJob = null;
        }
    }

    private void VerifyAndFinalize(ActiveJob job)
    {
        string status;
        string detail;

        if (!File.Exists(job.TargetPath))
        {
            status = "failed";
            detail = "The target file is missing after the write step.";
        }
        else
        {
            var afterBytes = File.ReadAllBytes(job.TargetPath);
            var intact = Sha256Hex(afterBytes).Equals(job.WrittenSha256, StringComparison.OrdinalIgnoreCase);
            var reformatted = false;
            if (!intact)
            {
                try
                {
                    var writtenNode = JsonNode.Parse(job.ContentBytes);
                    var afterNode = JsonNode.Parse(afterBytes);
                    reformatted = writtenNode != null && afterNode != null && JsonNode.DeepEquals(writtenNode, afterNode);
                }
                catch
                {
                    reformatted = false;
                }
            }

            if (job.ReloadLive && !job.PluginLoadedAfter)
            {
                status = "applied-unverified";
                detail = "The file was replaced, but the plugin did not report as loaded again within "
                    + $"{EnableSettleTimeout.TotalSeconds:0}s (enable dispatched: {job.EnableDispatched}). "
                    + "Check the plugin state in /xlplugins.";
            }
            else if (intact || reformatted)
            {
                status = job.ReloadLive ? "applied" : "applied-pending-load";
                detail = job.ReloadLive
                    ? "Config replaced and the plugin was reloaded; the new content is in place"
                        + (reformatted ? " (the plugin re-saved it in its own formatting)." : ".")
                    : "Config replaced. The plugin was not loaded, so the new config takes effect on its next load.";
            }
            else
            {
                status = "applied-unverified";
                detail = "The file was replaced, but its content differs from what was sent; "
                    + "the plugin likely adjusted its config while loading. Re-collect the config to see the effective values.";
            }
        }

        FinalizeJob(job.Envelope, job.InboxPath, status, detail);
    }

    private void FinalizeJob(ConfigRequestEnvelope envelope, string inboxPath, string status, string detail)
    {
        UpsertResult(envelope.Id, envelope.Target ?? string.Empty, envelope.PluginName, status, detail);
        Plugin.Log.Info("Config sync {Id}: {Status} ({Detail})", envelope.Id, status, detail);
        MoveToDone(inboxPath);
    }

    private void MoveToDone(string inboxPath)
    {
        try
        {
            if (!File.Exists(inboxPath))
                return;
            Directory.CreateDirectory(doneDirectory);
            var destination = Path.Combine(doneDirectory, Path.GetFileName(inboxPath));
            if (File.Exists(destination))
                File.Delete(destination);
            File.Move(inboxPath, destination);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to file away the processed config request {Path}.", inboxPath);
        }
    }

    // ------------------------------------------------------------------
    // Character-scoped overrides (v1.30.0)
    // ------------------------------------------------------------------

    private void LoadOverrides(bool force = false)
    {
        try
        {
            if (!File.Exists(overridesPath))
            {
                overrides ??= new ConfigOverridesFile();
                return;
            }

            // Other clients share this folder, so pick up registrations
            // another instance wrote.
            var writeUtc = File.GetLastWriteTimeUtc(overridesPath);
            if (!force && overrides != null && writeUtc == overridesFileWriteUtc)
                return;

            overrides = JsonSerializer.Deserialize<ConfigOverridesFile>(File.ReadAllText(overridesPath))
                        ?? new ConfigOverridesFile();
            overridesFileWriteUtc = writeUtc;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to load the character overrides file; keeping the current set.");
            overrides ??= new ConfigOverridesFile();
        }
    }

    private void SaveOverrides()
    {
        if (overrides == null)
            return;

        overrides.UpdatedAt = DateTimeOffset.Now.ToString("o");
        var json = JsonSerializer.Serialize(overrides, JsonOptions);
        var tmpPath = overridesPath + ".tmp";
        File.WriteAllText(tmpPath, json);
        if (File.Exists(overridesPath))
            File.Replace(tmpPath, overridesPath, null);
        else
            File.Move(tmpPath, overridesPath);
        overridesFileWriteUtc = File.GetLastWriteTimeUtc(overridesPath);
    }

    private void HandleCharacterOverrideRequest(ConfigRequestEnvelope envelope, string inboxPath)
    {
        if (string.IsNullOrWhiteSpace(envelope.CharacterName) || string.IsNullOrWhiteSpace(envelope.WorldName))
        {
            FinalizeJob(envelope, inboxPath, "failed",
                "A character-scoped request needs both CharacterName and WorldName.");
            return;
        }

        var targetPath = ResolveTargetPath(envelope.Target, out var targetError);
        if (targetPath == null)
        {
            FinalizeJob(envelope, inboxPath, "failed", targetError);
            return;
        }

        LoadOverrides(force: true);
        var store = overrides!;
        var key = CharacterKey(envelope.CharacterName, envelope.WorldName);
        var existing = store.Overrides.FirstOrDefault(o =>
            o.Target.Equals(envelope.Target, StringComparison.OrdinalIgnoreCase)
            && CharacterKey(o.CharacterName, o.WorldName).Equals(key, StringComparison.OrdinalIgnoreCase));

        if (envelope.ClearCharacterOverride)
        {
            if (existing == null)
            {
                FinalizeJob(envelope, inboxPath, "failed",
                    "No character override is registered for that target and character.");
                return;
            }

            var baseBytes = existing.BaseContentBase64 != null
                ? Convert.FromBase64String(existing.BaseContentBase64)
                : null;
            store.Overrides.Remove(existing);
            SaveOverrides();

            // If the cleared character is the one logged in here, put the
            // base config back right away.
            if (baseBytes != null && IsCurrentCharacter(key))
                EnqueueSwap(existing, targetPath, baseBytes, "base");

            FinalizeJob(envelope, inboxPath, "override-cleared",
                $"Character override for {envelope.CharacterName} ({envelope.WorldName}) on {envelope.Target} was removed.");
            return;
        }

        byte[] contentBytes;
        try
        {
            contentBytes = Convert.FromBase64String(envelope.ContentBase64 ?? string.Empty);
            using var _ = JsonDocument.Parse(contentBytes);
        }
        catch (Exception ex)
        {
            FinalizeJob(envelope, inboxPath, "failed",
                $"The override content is not valid base64 JSON: {ex.Message}");
            return;
        }

        // Same stale-baseline guard as a normal apply: the base snapshot
        // is taken from the current file, so refuse to register on top of
        // a file that changed after Muse's snapshot.
        if (!string.IsNullOrWhiteSpace(envelope.ExpectedSha256))
        {
            if (!File.Exists(targetPath)
                || !Sha256Hex(File.ReadAllBytes(targetPath)).Equals(
                    envelope.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                FinalizeJob(envelope, inboxPath, "aborted-stale",
                    "The target file changed after Muse's snapshot (hash mismatch); the override was not registered.");
                return;
            }
        }

        var contentSha = Sha256Hex(contentBytes);
        if (existing != null)
        {
            existing.PluginName = envelope.PluginName;
            existing.PluginInternalName = envelope.PluginInternalName;
            existing.Reload = envelope.Reload;
            existing.ContentBase64 = Convert.ToBase64String(contentBytes);
            existing.ContentSha256 = contentSha;
            existing.RegisteredAt = DateTimeOffset.Now.ToString("o");
        }
        else
        {
            // The base (everyone-else) content is captured once per
            // target: copied from a sibling override if one exists, else
            // read from the file as it stands now.
            var sibling = store.Overrides.FirstOrDefault(o =>
                o.Target.Equals(envelope.Target, StringComparison.OrdinalIgnoreCase));
            string? baseBase64;
            string? baseSha;
            if (sibling != null)
            {
                baseBase64 = sibling.BaseContentBase64;
                baseSha = sibling.BaseSha256;
            }
            else if (File.Exists(targetPath))
            {
                var current = File.ReadAllBytes(targetPath);
                baseBase64 = Convert.ToBase64String(current);
                baseSha = Sha256Hex(current);
            }
            else
            {
                baseBase64 = null;
                baseSha = null;
            }

            existing = new CharacterConfigOverride
            {
                Id = envelope.Id,
                Target = envelope.Target ?? string.Empty,
                PluginName = envelope.PluginName,
                PluginInternalName = envelope.PluginInternalName,
                Reload = envelope.Reload,
                CharacterName = envelope.CharacterName,
                WorldName = envelope.WorldName,
                ContentBase64 = Convert.ToBase64String(contentBytes),
                ContentSha256 = contentSha,
                BaseContentBase64 = baseBase64,
                BaseSha256 = baseSha,
                RegisteredAt = DateTimeOffset.Now.ToString("o"),
            };
            store.Overrides.Add(existing);
        }

        SaveOverrides();

        // If that character is logged in on this client right now, apply
        // immediately; otherwise the swap happens when they log in.
        if (IsCurrentCharacter(key))
            EnqueueSwap(existing, targetPath, contentBytes, "apply");

        FinalizeJob(envelope, inboxPath, "override-registered",
            $"Character override registered for {envelope.CharacterName} ({envelope.WorldName}) on {envelope.Target}. "
            + "It applies while that character is logged in; other characters keep the base config.");
    }

    private bool IsCurrentCharacter(string key)
    {
        if (characterProvider == null)
            return false;
        var (name, world, _) = characterProvider();
        return !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(world)
            && CharacterKey(name, world).Equals(key, StringComparison.OrdinalIgnoreCase);
    }

    private static string CharacterKey(string name, string world) => $"{name}@{world}";

    private void EvaluateCharacterOverrides()
    {
        if (characterProvider == null)
            return;

        LoadOverrides();
        if (overrides == null || overrides.Overrides.Count == 0)
            return;

        var (characterName, worldName, isBusy) = characterProvider();
        if (string.IsNullOrWhiteSpace(characterName) || string.IsNullOrWhiteSpace(worldName))
        {
            pendingCharacterKey = null;
            return;
        }

        var key = CharacterKey(characterName, worldName);
        if (!key.Equals(pendingCharacterKey, StringComparison.OrdinalIgnoreCase))
        {
            pendingCharacterKey = key;
            pendingCharacterSinceUtc = DateTime.UtcNow;
            return;
        }

        // Wait until the login has settled, and never swap mid-combat or
        // mid-zoning: the target plugin is about to be reloaded.
        if (isBusy || DateTime.UtcNow - pendingCharacterSinceUtc < CharacterStableDelay)
            return;

        if (key.Equals(evaluatedCharacterKey, StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var targetGroup in overrides.Overrides.GroupBy(
                     o => o.Target, StringComparer.OrdinalIgnoreCase))
        {
            var targetPath = ResolveTargetPath(targetGroup.Key, out _);
            if (targetPath == null || !File.Exists(targetPath))
                continue;

            var mine = targetGroup.FirstOrDefault(o =>
                CharacterKey(o.CharacterName, o.WorldName).Equals(key, StringComparison.OrdinalIgnoreCase));

            byte[] desiredBytes;
            string desiredHash;
            CharacterConfigOverride source;
            string suffix;
            if (mine != null)
            {
                desiredBytes = Convert.FromBase64String(mine.ContentBase64);
                desiredHash = mine.ContentSha256;
                source = mine;
                suffix = "apply";
            }
            else
            {
                source = targetGroup.First();
                if (source.BaseContentBase64 == null || source.BaseSha256 == null)
                    continue;
                desiredBytes = Convert.FromBase64String(source.BaseContentBase64);
                desiredHash = source.BaseSha256;
                suffix = "base";
            }

            var currentHash = Sha256Hex(File.ReadAllBytes(targetPath));
            if (currentHash.Equals(desiredHash, StringComparison.OrdinalIgnoreCase))
                continue;

            // Swap only away from a known state (the base or one of the
            // registered overrides for this target). Anything else means
            // the config was changed in game meanwhile; leave it alone
            // instead of overwriting the user's change.
            var known = targetGroup.Any(o =>
                currentHash.Equals(o.ContentSha256, StringComparison.OrdinalIgnoreCase)
                || (o.BaseSha256 != null
                    && currentHash.Equals(o.BaseSha256, StringComparison.OrdinalIgnoreCase)));
            if (!known)
            {
                Plugin.Log.Warning(
                    "Config sync: {Target} holds unknown content; skipping the character override swap.",
                    targetGroup.Key);
                continue;
            }

            EnqueueSwap(source, targetPath, desiredBytes, suffix);
        }

        evaluatedCharacterKey = key;
    }

    private void EnqueueSwap(CharacterConfigOverride source, string targetPath, byte[] contentBytes, string suffix)
    {
        var swapEnvelope = new ConfigRequestEnvelope
        {
            Id = $"swap-{source.Id}-{suffix}-{DateTime.Now:yyyyMMddHHmmss}",
            Target = source.Target,
            PluginName = source.PluginName,
            PluginInternalName = source.PluginInternalName,
            Reload = source.Reload,
        };
        pendingSwaps.Enqueue(new PendingSwap
        {
            Envelope = swapEnvelope,
            TargetPath = targetPath,
            ContentBytes = contentBytes,
        });
    }

    private void StartSwapJob(PendingSwap swap)
    {
        var envelope = swap.Envelope;
        var writtenSha = Sha256Hex(swap.ContentBytes);

        if (File.Exists(swap.TargetPath)
            && Sha256Hex(File.ReadAllBytes(swap.TargetPath)).Equals(writtenSha, StringComparison.OrdinalIgnoreCase))
        {
            UpsertResult(envelope.Id, envelope.Target, envelope.PluginName, "applied",
                "The character-scoped config was already in place; nothing to swap.");
            return;
        }

        UpsertResult(envelope.Id, envelope.Target, envelope.PluginName, "processing",
            "Applying the character-scoped config for the currently logged-in character.");

        if (File.Exists(swap.TargetPath))
            BackupCurrentFile(envelope.Target, swap.TargetPath);

        var job = new ActiveJob
        {
            Envelope = envelope,
            InboxPath = string.Empty,
            TargetPath = swap.TargetPath,
            ContentBytes = swap.ContentBytes,
            WrittenSha256 = writtenSha,
        };

        job.MatchedPlugin = FindTargetPlugin(envelope);
        if (job.MatchedPlugin != null
            && job.MatchedPlugin.InternalName.Equals("MuseStatusExporter", StringComparison.OrdinalIgnoreCase))
        {
            FinalizeJob(envelope, string.Empty, "failed",
                "Refusing to reload Muse Status Exporter itself.");
            return;
        }

        job.ReloadLive = envelope.Reload && job.MatchedPlugin is { IsLoaded: true };
        job.Step = job.ReloadLive ? JobStep.Disable : JobStep.Write;
        job.StepReadyUtc = DateTime.UtcNow;
        activeJob = job;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private IExposedPlugin? FindTargetPlugin(ConfigRequestEnvelope envelope)
        => FindPlugin(envelope.PluginInternalName, envelope.PluginName);

    private IExposedPlugin? FindPlugin(string? internalName, string? displayName)
    {
        try
        {
            var plugins = Plugin.PluginInterface.InstalledPlugins;
            if (!string.IsNullOrWhiteSpace(internalName))
            {
                var byInternal = plugins.FirstOrDefault(p =>
                    p.InternalName.Equals(internalName, StringComparison.OrdinalIgnoreCase));
                if (byInternal != null)
                    return byInternal;
            }

            if (!string.IsNullOrWhiteSpace(displayName))
            {
                return plugins.FirstOrDefault(p =>
                    p.Name.Equals(displayName, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to enumerate installed plugins.");
        }

        return null;
    }

    private static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 8 || id.Length > 64)
            return false;
        return id.All(c => char.IsLetterOrDigit(c) || c == '-');
    }

    private string? ResolveTargetPath(string? target, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(target))
        {
            error = "Target is empty.";
            return null;
        }

        var normalized = target.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            error = "Target must be a relative path under pluginConfigs.";
            return null;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            error = "Target contains invalid path segments.";
            return null;
        }

        if (!segments[^1].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            error = "Target must be a .json file.";
            return null;
        }

        if (segments[0].Equals("MuseStatusExporter", StringComparison.OrdinalIgnoreCase))
        {
            error = "Refusing to modify Muse Status Exporter's own config folder.";
            return null;
        }

        var rootFull = Path.GetFullPath(pluginConfigsRoot);
        var full = Path.GetFullPath(Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, segments)));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            error = "Target escapes the pluginConfigs folder.";
            return null;
        }

        return full;
    }

    private void BackupCurrentFile(string target, string targetPath)
    {
        var safeName = target.Replace('\\', '/').Replace('/', '_');
        var backupDir = Path.Combine(backupRoot, safeName);
        Directory.CreateDirectory(backupDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupPath = Path.Combine(backupDir, $"{stamp}.json");
        var suffix = 1;
        while (File.Exists(backupPath))
            backupPath = Path.Combine(backupDir, $"{stamp}-{suffix++}.json");
        File.Copy(targetPath, backupPath);
    }

    private static string Sha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private enum JobStep
    {
        Disable,
        WaitUnload,
        Write,
        Enable,
        Verify,
    }

    private sealed class PendingSwap
    {
        public required ConfigRequestEnvelope Envelope { get; init; }
        public required string TargetPath { get; init; }
        public required byte[] ContentBytes { get; init; }
    }

    private sealed class ActiveJob
    {
        public required ConfigRequestEnvelope Envelope { get; init; }
        public required string InboxPath { get; init; }
        public required string TargetPath { get; init; }
        public required byte[] ContentBytes { get; init; }
        public required string WrittenSha256 { get; init; }
        public IExposedPlugin? MatchedPlugin { get; set; }
        public bool ReloadLive { get; set; }
        public JobStep Step { get; set; }
        public DateTime StepReadyUtc { get; set; }
        public DateTime DisableStartedUtc { get; set; }
        public DateTime VerifyStartedUtc { get; set; }
        public bool DisableDispatched { get; set; }
        public bool EnableDispatched { get; set; }
        public bool PluginLoadedAfter { get; set; }
    }
}

/// <summary>One config-change request delivered through the uploader.</summary>
public sealed class ConfigRequestEnvelope
{
    public string Id { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? PluginName { get; set; }
    public string? PluginInternalName { get; set; }
    public bool Reload { get; set; }
    public string? ExpectedSha256 { get; set; }
    public string ContentBase64 { get; set; } = string.Empty;

    // Character-scoped override (v1.30.0): when CharacterName and
    // WorldName are set, this envelope registers (or, with
    // ClearCharacterOverride, removes) a per-character override for the
    // target instead of replacing the file immediately.
    public string? CharacterName { get; set; }
    public string? WorldName { get; set; }
    public bool ClearCharacterOverride { get; set; }
}

/// <summary>
/// One registered character-scoped override, persisted in
/// "config-character-overrides.json" inside this plugin's config folder.
/// The base content is the target file as it was when the first override
/// for that target was registered; every override for the same target
/// carries the same base.
/// </summary>
public sealed class CharacterConfigOverride
{
    public string Id { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? PluginName { get; set; }
    public string? PluginInternalName { get; set; }
    public bool Reload { get; set; } = true;
    public string CharacterName { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public string? BaseContentBase64 { get; set; }
    public string? BaseSha256 { get; set; }
    public string RegisteredAt { get; set; } = string.Empty;
}

/// <summary>The persisted set of character-scoped overrides.</summary>
public sealed class ConfigOverridesFile
{
    public string UpdatedAt { get; set; } = string.Empty;
    public List<CharacterConfigOverride> Overrides { get; set; } = [];
}

/// <summary>The results file uploaded back to Muse.</summary>
public sealed class ConfigResultsFile
{
    public string UpdatedAt { get; set; } = string.Empty;
    public List<ConfigResultEntry> Results { get; set; } = [];
}

public sealed class ConfigResultEntry
{
    public string Id { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? PluginName { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
}
