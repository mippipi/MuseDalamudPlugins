using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace MuseStatusExporter;

/// <summary>
/// Holds Wrath Combo's auto-rotation off while FFXIVMinion is driving
/// this client through an instanced duty (e.g. Kitanoi Dungeon
/// Framework runs), and restores it afterwards (v1.31.0).
///
/// Wrath is controlled exactly the way Questionable does it: through
/// Wrath's IPC lease. This plugin registers a lease
/// ("WrathCombo.RegisterForLease"), forces auto-rotation off under that
/// lease ("WrathCombo.SetAutoRotationState"), and releases the lease
/// ("WrathCombo.ReleaseControl") when the run ends. The user's own
/// Wrath configuration is never read or modified; the lease override
/// simply takes precedence while it is held.
///
/// Detection: FFXIVMinion is a separate bot framework whose addons
/// (KDF included) expose no Dalamud-visible state, so "Minion is
/// running this client" is detected from the game process itself: an
/// injected module whose name contains "minion". Combined with
/// ConditionFlag.BoundByDuty this means "a Minion-driven duty run is in
/// progress on this client". The matched module names are exported in
/// the status snapshot (MinionModules) so the detection can be verified
/// against the real machine.
///
/// v1.33.0 diagnostic: on the real machine the guard never matched even
/// with Minion attached, so the snapshot now also exports every process
/// module name (ProcessModules) and the last module-enumeration error
/// (MinionModuleScanError, null on success). That distinguishes "the
/// enumeration works but no module name contains 'minion'" from "the
/// enumeration itself is failing".
///
/// If the user turns auto-rotation back on by hand while the lease is
/// held (Wrath lets the user override a lease), the guard treats that
/// as a deliberate override: it releases its claim and stays out of the
/// way until the current duty ends.
/// </summary>
internal sealed class WrathMinionGuard : IDisposable
{
    private static readonly TimeSpan ModuleScanInterval = TimeSpan.FromSeconds(5);

    private readonly Func<bool> isEnabled;
    private readonly ICallGateSubscriber<bool> ipcReady;
    private readonly ICallGateSubscriber<string, string, Guid?> registerForLease;
    private readonly ICallGateSubscriber<bool> getAutoRotationState;
    private readonly ICallGateSubscriber<Guid, bool, object> setAutoRotationState;
    private readonly ICallGateSubscriber<Guid, object> releaseControl;

    private Guid? lease;
    private bool holding;
    private bool suppressedUntilDutyEnd;
    private DateTime lastModuleScanUtc = DateTime.MinValue;
    private List<string> minionModules = [];
    private List<string> allModules = [];
    private string? moduleScanError;
    private bool ipcUnavailableLogged;

    public WrathMinionGuard(Func<bool> isEnabled)
    {
        this.isEnabled = isEnabled;
        var ipc = Plugin.PluginInterface;
        ipcReady = ipc.GetIpcSubscriber<bool>("WrathCombo.IPCReady");
        registerForLease = ipc.GetIpcSubscriber<string, string, Guid?>("WrathCombo.RegisterForLease");
        getAutoRotationState = ipc.GetIpcSubscriber<bool>("WrathCombo.GetAutoRotationState");
        setAutoRotationState = ipc.GetIpcSubscriber<Guid, bool, object>("WrathCombo.SetAutoRotationState");
        releaseControl = ipc.GetIpcSubscriber<Guid, object>("WrathCombo.ReleaseControl");
    }

    /// <summary>Whether an injected module name matched "minion" at the last scan.</summary>
    public bool MinionAttached => minionModules.Count > 0;

    /// <summary>The module names that matched at the last scan (for verification).</summary>
    public IReadOnlyList<string> MinionModuleNames => minionModules;

    /// <summary>
    /// All process module names seen at the last scan, sorted and
    /// de-duplicated (v1.33.0 diagnostic). Used to identify the module
    /// name FFXIVMinion actually injects under, in case it does not
    /// contain "minion".
    /// </summary>
    public IReadOnlyList<string> AllModuleNames => allModules;

    /// <summary>
    /// The error from the last module enumeration, or null when the
    /// enumeration succeeded (v1.33.0 diagnostic). Lets an export show
    /// whether enumeration itself is failing, as opposed to succeeding
    /// with no "minion" module present.
    /// </summary>
    public string? ModuleScanError => moduleScanError;

    /// <summary>
    /// Runs the throttled module scan now, so an export taken right
    /// after this call reflects the latest scan result.
    /// </summary>
    public void RefreshModuleScan() => ScanModulesThrottled();

    /// <summary>Whether this guard is currently forcing auto-rotation off via its lease.</summary>
    public bool Holding => holding;

    /// <summary>Advances the guard. Called about every two seconds.</summary>
    public void Tick()
    {
        try
        {
            // The module scan runs even while the feature is off, so the
            // exported MinionAttached state always reflects reality.
            ScanModulesThrottled();

            if (!isEnabled())
            {
                if (holding)
                    Release("the feature was turned off");
                suppressedUntilDutyEnd = false;
                return;
            }

            var inDuty = Plugin.ObjectTable.LocalPlayer != null
                         && Plugin.Condition[ConditionFlag.BoundByDuty];
            var shouldHold = MinionAttached && inDuty;

            if (!shouldHold)
            {
                if (holding)
                    Release("the duty ended or Minion detached");
                suppressedUntilDutyEnd = false;
                return;
            }

            if (suppressedUntilDutyEnd)
                return;

            if (!holding)
            {
                TryHold();
                return;
            }

            // While holding, watch for the user overriding the lease in
            // Wrath's UI (auto-rotation back on despite our override).
            var state = GetAutoRotationStateSafe();
            if (state == true)
            {
                Plugin.Log.Info("Wrath auto-rotation was turned back on manually; "
                    + "releasing the lease and staying out of the way until this duty ends.");
                Release("the user overrode the lease");
                suppressedUntilDutyEnd = true;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Wrath/Minion guard tick failed.");
        }
    }

    public void Dispose()
    {
        if (holding)
            Release("the plugin is unloading");
    }

    private void ScanModulesThrottled()
    {
        var now = DateTime.UtcNow;
        if (now - lastModuleScanUtc < ModuleScanInterval)
            return;
        lastModuleScanUtc = now;

        try
        {
            var names = new List<string>();
            var matched = new List<string>();
            foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
            {
                names.Add(module.ModuleName);
                if (module.ModuleName.Contains("minion", StringComparison.OrdinalIgnoreCase))
                    matched.Add(module.ModuleName);
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            allModules = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            moduleScanError = null;

            if (matched.Count > 0 && minionModules.Count == 0)
                Plugin.Log.Info("FFXIVMinion detected in this client (modules: {Modules}).",
                    string.Join(", ", matched));
            minionModules = matched;
        }
        catch (Exception ex)
        {
            moduleScanError = $"{ex.GetType().Name}: {ex.Message}";
            Plugin.Log.Warning(ex, "Failed to enumerate process modules for Minion detection.");
        }
    }

    private void TryHold()
    {
        if (!IpcReadySafe())
            return;

        lease ??= RegisterForLeaseSafe();
        if (lease == null)
            return;

        try
        {
            setAutoRotationState.InvokeFunc(lease.Value, false);
        }
        catch (Exception ex) when (ex is IpcError or InvalidOperationException)
        {
            Plugin.Log.Warning(ex, "Wrath IPC SetAutoRotationState failed.");
            lease = null;
            return;
        }

        if (GetAutoRotationStateSafe() == false)
        {
            holding = true;
            Plugin.Log.Info("Wrath auto-rotation is now held off (Minion duty run in progress).");
        }
    }

    private void Release(string reason)
    {
        if (lease != null)
        {
            try
            {
                releaseControl.InvokeAction(lease.Value);
            }
            catch (Exception ex) when (ex is IpcError or InvalidOperationException)
            {
                Plugin.Log.Warning(ex, "Wrath IPC ReleaseControl failed ({Reason}).", reason);
            }
        }

        if (holding)
            Plugin.Log.Info("Wrath auto-rotation lease released ({Reason}); the user's own setting applies again.", reason);
        lease = null;
        holding = false;
    }

    private bool IpcReadySafe()
    {
        try
        {
            return ipcReady.InvokeFunc();
        }
        catch (Exception ex) when (ex is IpcError or InvalidOperationException)
        {
            if (!ipcUnavailableLogged)
            {
                ipcUnavailableLogged = true;
                Plugin.Log.Info("Wrath Combo IPC is not available; the auto-rotation guard stays idle.");
            }
            return false;
        }
    }

    private Guid? RegisterForLeaseSafe()
    {
        try
        {
            var id = registerForLease.InvokeFunc("MuseStatusExporter", "Muse Status Exporter");
            if (id == null)
                Plugin.Log.Warning("Wrath Combo refused the IPC lease registration.");
            return id;
        }
        catch (Exception ex) when (ex is IpcError or InvalidOperationException)
        {
            Plugin.Log.Warning(ex, "Wrath IPC RegisterForLease failed.");
            return null;
        }
    }

    private bool? GetAutoRotationStateSafe()
    {
        try
        {
            return getAutoRotationState.InvokeFunc();
        }
        catch (Exception ex) when (ex is IpcError or InvalidOperationException)
        {
            Plugin.Log.Warning(ex, "Wrath IPC GetAutoRotationState failed.");
            return null;
        }
    }
}
