using System.Runtime.InteropServices;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public enum HotkeyRegistrationState
{
    Unassigned,
    Registered,
    ConflictExternal
}

public sealed record HotkeyActionTarget(
    SplitPresetId? SplitPresetId,
    string? CustomZoneId,
    UtilityActionId? UtilityActionId = null,
    string? LayoutSwitchId = null);

/// <summary>
/// Manages global Win32 RegisterHotKey bindings (with MOD_NOREPEAT) on the UI thread.
/// Tracks per-action registration status across active profile's splits, utilities,
/// layout-switch shortcuts, and active layout's designated areas.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private readonly MessageWindow _messageWindow;
    private readonly DiagnosticsService? _diagnostics;

    private readonly Dictionary<int, HotkeyActionTarget> _idToTarget = [];
    private readonly Dictionary<SplitPresetId, HotkeyRegistrationState> _splitStates = [];
    private readonly Dictionary<UtilityActionId, HotkeyRegistrationState> _utilityStates = [];
    private readonly Dictionary<string, HotkeyRegistrationState> _zoneStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HotkeyRegistrationState> _layoutSwitchStates = new(StringComparer.Ordinal);
    private int _nextId = 1000;
    private bool _disposed;

    public event Action<HotkeyActionTarget>? ActionTriggered;
    public event Action? RegistrationsUpdated;

    public HotkeyService(MessageWindow messageWindow, DiagnosticsService? diagnostics = null)
    {
        _messageWindow = messageWindow;
        _diagnostics = diagnostics;
        _messageWindow.HotkeyPressed += OnHotkeyPressed;
    }

    public HotkeyRegistrationState GetSplitState(SplitPresetId presetId) =>
        _splitStates.TryGetValue(presetId, out var state) ? state : HotkeyRegistrationState.Unassigned;

    public HotkeyRegistrationState GetUtilityState(UtilityActionId actionId) =>
        _utilityStates.TryGetValue(actionId, out var state) ? state : HotkeyRegistrationState.Unassigned;

    public HotkeyRegistrationState GetZoneState(string zoneId) =>
        _zoneStates.TryGetValue(zoneId, out var state) ? state : HotkeyRegistrationState.Unassigned;

    public HotkeyRegistrationState GetLayoutSwitchState(string layoutId) =>
        _layoutSwitchStates.TryGetValue(layoutId, out var state) ? state : HotkeyRegistrationState.Unassigned;

    public void Reconcile(AppConfig config)
    {
        UnregisterAll();
        _splitStates.Clear();
        _utilityStates.Clear();
        _zoneStates.Clear();
        _layoutSwitchStates.Clear();

        var activeProfile = config.GetActiveProfile();

        foreach (var preset in SplitPresets.All)
        {
            if (!activeProfile.SplitHotkeys.TryGetValue(preset.Id, out var binding) || binding is null)
            {
                _splitStates[preset.Id] = HotkeyRegistrationState.Unassigned;
                continue;
            }

            if (!HotkeyValidator.Validate(binding).IsValid)
            {
                _splitStates[preset.Id] = HotkeyRegistrationState.Unassigned;
                continue;
            }

            bool ok = TryRegisterInternal(binding, new HotkeyActionTarget(preset.Id, null, null, null));
            _splitStates[preset.Id] = ok
                ? HotkeyRegistrationState.Registered
                : HotkeyRegistrationState.ConflictExternal;
        }

        foreach (var util in UtilityActions.All)
        {
            if (!activeProfile.UtilityHotkeys.TryGetValue(util.Id, out var binding) || binding is null)
            {
                _utilityStates[util.Id] = HotkeyRegistrationState.Unassigned;
                continue;
            }

            if (!HotkeyValidator.Validate(binding).IsValid)
            {
                _utilityStates[util.Id] = HotkeyRegistrationState.Unassigned;
                continue;
            }

            bool ok = TryRegisterInternal(binding, new HotkeyActionTarget(null, null, util.Id, null));
            _utilityStates[util.Id] = ok
                ? HotkeyRegistrationState.Registered
                : HotkeyRegistrationState.ConflictExternal;
        }

        // v1.3: Global layout-switch shortcuts (custom layouts + built-in split templates)
        foreach (var layout in config.GetAllSelectableLayouts())
        {
            var binding = config.GetLayoutSwitchHotkey(layout.Id);
            if (binding is null || !HotkeyValidator.Validate(binding).IsValid)
            {
                _layoutSwitchStates[layout.Id] = HotkeyRegistrationState.Unassigned;
                continue;
            }

            bool ok = TryRegisterInternal(binding, new HotkeyActionTarget(null, null, null, layout.Id));
            _layoutSwitchStates[layout.Id] = ok
                ? HotkeyRegistrationState.Registered
                : HotkeyRegistrationState.ConflictExternal;
        }

        // Active custom layout's designated-area hotkeys
        var activeLayout = config.GetActiveLayout();
        if (!activeLayout.IsBuiltInTemplate)
        {
            foreach (var zone in activeLayout.Zones)
            {
                if (zone.Hotkey is null)
                {
                    _zoneStates[zone.Id] = HotkeyRegistrationState.Unassigned;
                    continue;
                }

                if (!HotkeyValidator.Validate(zone.Hotkey).IsValid)
                {
                    _zoneStates[zone.Id] = HotkeyRegistrationState.Unassigned;
                    continue;
                }

                bool ok = TryRegisterInternal(zone.Hotkey, new HotkeyActionTarget(null, zone.Id, null, null));
                _zoneStates[zone.Id] = ok
                    ? HotkeyRegistrationState.Registered
                    : HotkeyRegistrationState.ConflictExternal;
            }
        }

        RegistrationsUpdated?.Invoke();
    }

    public void UnregisterAll()
    {
        foreach (int id in _idToTarget.Keys)
        {
            NativeMethods.UnregisterHotKey(_messageWindow.Handle, id);
        }
        _idToTarget.Clear();
        _nextId = 1000;
    }

    private bool TryRegisterInternal(HotkeyBinding binding, HotkeyActionTarget target)
    {
        int id = _nextId++;
        uint mods = binding.GetWin32ModifierFlags(includeNoRepeat: true);
        uint vk = (uint)binding.VirtualKey;

        bool ok = NativeMethods.RegisterHotKey(_messageWindow.Handle, id, mods, vk);
        if (ok)
        {
            _idToTarget[id] = target;
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        _diagnostics?.Warn("Hotkey", $"RegisterHotKey failed (vk=0x{vk:X2}, mods=0x{mods:X4}, err={err}).");
        return false;
    }

    private void OnHotkeyPressed(int id)
    {
        if (_idToTarget.TryGetValue(id, out var target))
        {
            ActionTriggered?.Invoke(target);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _messageWindow.HotkeyPressed -= OnHotkeyPressed;
        UnregisterAll();
    }
}
