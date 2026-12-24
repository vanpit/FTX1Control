using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace FTX1Control.Services;

internal static class EncoderKeyboardStateTracker
{
    private const uint RawInput = 0x10000003;
    private const uint RawInputSink = 0x00000100;
    private const uint RawInputRemove = 0x00000001;
    private const uint RawKeyboardType = 1;
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmWtsSessionChange = 0x02B1;
    private const uint PowerResumeCritical = 0x0006;
    private const uint PowerResumeSuspend = 0x0007;
    private const uint PowerResumeAutomatic = 0x0012;
    private const ulong WtsConsoleConnect = 1;
    private const ulong WtsConsoleDisconnect = 2;
    private const ulong WtsRemoteConnect = 3;
    private const ulong WtsRemoteDisconnect = 4;
    private const ulong WtsSessionLogon = 5;
    private const ulong WtsSessionLogoff = 6;
    private const ulong WtsSessionLock = 7;
    private const ulong WtsSessionUnlock = 8;
    private const uint MapVirtualKeyScanCodeToVirtualKeyEx = 3;
    private const uint KeyDown = 0x0100;
    private const uint KeyUp = 0x0101;
    private const uint SystemKeyDown = 0x0104;
    private const uint SystemKeyUp = 0x0105;
    private const ushort KeyboardE0 = 0x0002;
    private const uint WmInput = 0x00FF;
    private const int VirtualKeyShift = 0x10;
    private const int VirtualKeyControl = 0x11;
    private const int VirtualKeyAlt = 0x12;
    private const int VirtualKeyLeftShift = 0xA0;
    private const int VirtualKeyRightShift = 0xA1;
    private const int VirtualKeyLeftControl = 0xA2;
    private const int VirtualKeyRightControl = 0xA3;
    private const int VirtualKeyLeftAlt = 0xA4;
    private const int VirtualKeyRightAlt = 0xA5;
    private const int VirtualKeyLeftWindows = 0x5B;
    private const int VirtualKeyRightWindows = 0x5C;
    private const uint WtsNotifyForThisSession = 0;

    private static readonly object Gate = new();
    private static readonly bool[] KeyDownStates = new bool[256];
    private const int VirtualKeyEscape = 0x1B;
    internal static event Action? EscapePressed;
    internal static event Action? TuningOsdShortcutPressed;
    internal static event Action<bool>? TuningOsdShortcutHoldChanged;
    internal static event Action? PinOsdShortcutPressed;
    internal static event Action? CancelFramesShortcutPressed;
    internal static event Action? SendCallsignShortcutPressed;
    internal static event Action? RemovePinnedFrequencyShortcutPressed;
    internal static event Action? HudPinShortcutPressed;
    internal static event Action<EncoderModifiers>? ShortcutCaptureChanged;
    private static EncoderModifiers _pinOsdShortcut = EncoderModifiers.Control | EncoderModifiers.AltGr;
    private static EncoderModifiers _cancelFramesShortcut;
    private static EncoderModifiers _sendCallsignShortcut;
    private static EncoderModifiers _removePinnedFrequencyShortcut;
    private static EncoderModifiers _hudPinShortcut;
    private static bool _pinGestureActive;
    private static bool _pinGestureCancelled;
    private static bool _cancelFramesGestureActive;
    private static bool _cancelFramesGestureCancelled;
    private static bool _sendCallsignGestureActive;
    private static bool _sendCallsignGestureCancelled;
    private static bool _removePinnedFrequencyGestureActive;
    private static bool _hudPinGestureActive;
    private static bool _removePinnedFrequencyGestureCancelled;
    private static bool _hudPinGestureCancelled;
    private static bool _capturingShortcut;
    private static bool _pinInputActive;
    private static bool _gamingEditorActive;
    private static bool _altGrSyntheticControl;
    private static readonly List<(int Key, bool Down, int Time)> PendingRawKeys = new();
    private static DispatcherTimer? _rawKeyTimer;
    private static EncoderModifiers _tuningOsdShortcutModifiers = EncoderModifiers.Windows | EncoderModifiers.Shift;
    private static bool _shortcutGestureActive;
    private static bool _shortcutGestureCancelled;
    private static bool _suppressNextShortcutPress;
    private static TopLevel? _topLevel;
    private static IntPtr _targetWindowHandle;
    private static Win32Properties.CustomWndProcHookCallback? _windowProcedureHook;
    private static bool _isRegistered;
    private static bool _sessionNotificationsRegistered;
    private static long _lastKeyboardRestoreTimestamp;

    // Keep legacy modifier bits intact; the next byte stores an optional Windows virtual key.
    internal static int ShortcutKey(EncoderModifiers shortcut) => ((int)shortcut >> 8) & 0xFF;
    internal static EncoderModifiers WithShortcutKey(EncoderModifiers modifiers, int key) =>
        modifiers | (EncoderModifiers)(key << 8);
    internal static bool IsValidShortcut(EncoderModifiers shortcut)
    {
        var value = (int)shortcut;
        var key = ShortcutKey(shortcut);
        return (value & ~0xFF1F) == 0
            && (key == 0 || IsShortcutKey(key));
    }

    internal static void ConfigureRemovePinnedFrequencyShortcut(EncoderModifiers shortcut)
    {
        lock (Gate)
        {
            _removePinnedFrequencyShortcut = shortcut;
            _removePinnedFrequencyGestureActive = _removePinnedFrequencyGestureCancelled = false;
        }
    }
    internal static void ConfigureHudPinShortcut(EncoderModifiers shortcut)
    {
        lock (Gate)
        {
            _hudPinShortcut = shortcut;
            _hudPinGestureActive = _hudPinGestureCancelled = false;
        }
    }

    internal static void ConfigureCancelFramesShortcut(EncoderModifiers shortcut)
    {
        lock (Gate)
        {
            _cancelFramesShortcut = shortcut;
            _cancelFramesGestureActive = false;
            _cancelFramesGestureCancelled = false;
        }
    }

    internal static void ConfigureSendCallsignShortcut(EncoderModifiers shortcut)
    {
        lock (Gate)
        {
            _sendCallsignShortcut = shortcut;
            _sendCallsignGestureActive = _sendCallsignGestureCancelled = false;
        }
    }

    internal static EncoderModifiers ReadShortcutCandidate()
    {
        lock (Gate)
        {
            var modifiers = ReadCurrentModifiers();
            for (var key = 0x08; key <= 0xFE; key++)
                if (KeyDownStates[key] && IsShortcutKey(key))
                    return WithShortcutKey(modifiers, key);
            return modifiers;
        }
    }

    private static bool IsShortcutKey(int key) =>
        key is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x70 and <= 0x7B
            or >= 0xBA and <= 0xBF or >= 0xDB and <= 0xDE;

    internal static void SetShortcutCapture(bool capturing)
    {
        bool wasHeld;
        lock (Gate)
        {
            wasHeld = _shortcutGestureActive && !_shortcutGestureCancelled;
            _capturingShortcut = capturing;
            _shortcutGestureActive = _pinGestureActive = false;
            _shortcutGestureCancelled = _pinGestureCancelled = false;
            _cancelFramesGestureActive = _cancelFramesGestureCancelled = false;
            _sendCallsignGestureActive = _sendCallsignGestureCancelled = false;
            _removePinnedFrequencyGestureActive = _removePinnedFrequencyGestureCancelled = false;
            _hudPinGestureActive = _hudPinGestureCancelled = false;
        }
        if (wasHeld) TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    internal static void SetGamingEditorActive(bool active)
    {
        // Process already queued raw keys in their original context, especially Escape.
        if (PendingRawKeys.Count > 0) FlushRawKeys();
        SetPinInputActive(active);
        lock (Gate) _gamingEditorActive = active;
    }

    internal static void SetPinInputActive(bool active)
    {
        bool wasHeld;
        lock (Gate)
        {
            wasHeld = _shortcutGestureActive && !_shortcutGestureCancelled;
            _pinInputActive = active;
            _shortcutGestureActive = _pinGestureActive = false;
            _shortcutGestureCancelled = _pinGestureCancelled = false;
            _cancelFramesGestureActive = _cancelFramesGestureCancelled = false;
            _sendCallsignGestureActive = _sendCallsignGestureCancelled = false;
            _removePinnedFrequencyGestureActive = _removePinnedFrequencyGestureCancelled = false;
            _hudPinGestureActive = _hudPinGestureCancelled = false;
        }
        if (wasHeld) TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    internal static void ConfigurePinOsdShortcut(EncoderModifiers shortcut)
    {
        lock (Gate)
        {
            _pinOsdShortcut = shortcut;
            _pinGestureActive = _pinGestureCancelled = false;
        }
    }

    internal static bool IsPressed(int virtualKey)
    {
        if (!OperatingSystem.IsWindows() || (uint)virtualKey >= KeyDownStates.Length)
            return false;

        lock (Gate)
        {
            if (_isRegistered)
                return KeyDownStates[virtualKey];
        }

        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    internal static bool IsTrackedKeyPressed(int virtualKey)
    {
        if ((uint)virtualKey >= KeyDownStates.Length)
            return false;

        lock (Gate)
            return KeyDownStates[virtualKey];
    }

    internal static void UpdateKeyState(int virtualKey, bool isDown)
    {
        if ((uint)virtualKey >= KeyDownStates.Length)
            return;

        var escapePressed = false;
        var shortcutPressed = false;
        var pinPressed = false;
        var cancelFramesPressed = false;
        var sendCallsignPressed = false;
        var removePinnedFrequencyPressed = false;
        var hudPinPressed = false;
        EncoderModifiers? capture = null;
        bool wasHeld;
        bool isHeld;
        lock (Gate)
        {
            wasHeld = _shortcutGestureActive && !_shortcutGestureCancelled;
            var wasDown = KeyDownStates[virtualKey];
            SetKeyDown(virtualKey, isDown);
            // Avalonia owns editing shortcuts. Keep tracking key-up transitions for the encoder.
            if (_gamingEditorActive) return;
            escapePressed = virtualKey == VirtualKeyEscape && isDown && !wasDown;
            if (_capturingShortcut)
            {
                if (isDown && !wasDown && (IsModifierKey(virtualKey) || IsShortcutKey(virtualKey)))
                    capture = ReadShortcutCandidate();
            }
            else
            {
                cancelFramesPressed = UpdateCancelFramesGesture(virtualKey, isDown, wasDown);
                sendCallsignPressed = UpdateSimpleShortcutGesture(_sendCallsignShortcut,
                    ref _sendCallsignGestureActive, ref _sendCallsignGestureCancelled, virtualKey, isDown, wasDown);
                removePinnedFrequencyPressed = UpdateSimpleShortcutGesture(_removePinnedFrequencyShortcut,
                    ref _removePinnedFrequencyGestureActive, ref _removePinnedFrequencyGestureCancelled, virtualKey, isDown, wasDown);
                if (!_pinInputActive)
                {
                    hudPinPressed = UpdateSimpleShortcutGesture(_hudPinShortcut,
                        ref _hudPinGestureActive, ref _hudPinGestureCancelled, virtualKey, isDown, wasDown);
                    shortcutPressed = UpdateShortcutGesture(virtualKey, isDown, wasDown);
                    pinPressed = UpdatePinGesture(virtualKey, isDown, wasDown);
                }
            }
            isHeld = _shortcutGestureActive && !_shortcutGestureCancelled;
        }
        if (wasHeld != isHeld)
            TuningOsdShortcutHoldChanged?.Invoke(isHeld);
        if (escapePressed)
            EscapePressed?.Invoke();
        if (shortcutPressed)
            TuningOsdShortcutPressed?.Invoke();
        if (pinPressed)
            PinOsdShortcutPressed?.Invoke();
        if (cancelFramesPressed)
            CancelFramesShortcutPressed?.Invoke();
        if (sendCallsignPressed)
            SendCallsignShortcutPressed?.Invoke();
        if (removePinnedFrequencyPressed)
            RemovePinnedFrequencyShortcutPressed?.Invoke();
        if (hudPinPressed)
            HudPinShortcutPressed?.Invoke();
        if (capture.HasValue)
            ShortcutCaptureChanged?.Invoke(capture.Value);
    }

    internal static void ConfigureTuningOsdShortcut(EncoderModifiers modifiers)
    {
        bool wasHeld;
        lock (Gate)
        {
            wasHeld = _shortcutGestureActive && !_shortcutGestureCancelled;
            _tuningOsdShortcutModifiers = modifiers;
            _shortcutGestureActive = false;
            _shortcutGestureCancelled = false;
            _suppressNextShortcutPress = false;
        }
        if (wasHeld)
            TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    internal static void SuppressNextTuningOsdShortcutPress()
    {
        lock (Gate)
            _suppressNextShortcutPress = true;
    }

    internal static void NotifyEncoderActivity()
    {
        bool wasHeld;
        lock (Gate)
        {
            wasHeld = _shortcutGestureActive && !_shortcutGestureCancelled;
            if (_shortcutGestureActive)
                _shortcutGestureCancelled = true;
            if (_pinGestureActive)
                _pinGestureCancelled = true;
            if (_hudPinGestureActive) _hudPinGestureCancelled = true;
            _suppressNextShortcutPress = false;
        }
        if (wasHeld)
            TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    private static bool UpdateShortcutGesture(int virtualKey, bool isDown, bool wasDown)
    {
        var key = ShortcutKey(_tuningOsdShortcutModifiers);
        if (key != 0)
            return isDown && !wasDown && virtualKey == key
                && !HasOtherNonModifierKey(key)
                && WithShortcutKey(ReadCurrentModifiers(), key) == _tuningOsdShortcutModifiers;
        var isModifier = IsModifierKey(virtualKey);
        if (_tuningOsdShortcutModifiers == EncoderModifiers.None)
        {
            _shortcutGestureActive = false;
            _shortcutGestureCancelled = false;
            return false;
        }

        if (!_shortcutGestureActive)
        {
            if (isModifier && isDown && !wasDown && !HasOtherNonModifierKey(0)
                && ReadCurrentModifiers() == _tuningOsdShortcutModifiers)
            {
                _shortcutGestureActive = true;
                _shortcutGestureCancelled = false;
            }
            return false;
        }

        if (isDown && !wasDown && !isModifier)
            _shortcutGestureCancelled = true;
        else if (isDown && !wasDown && isModifier
            && (ReadModifier(virtualKey) & _tuningOsdShortcutModifiers) == 0)
            _shortcutGestureCancelled = true;

        if (!isDown && wasDown && isModifier
            && (ReadModifier(virtualKey) & _tuningOsdShortcutModifiers) != 0
            && ReadCurrentModifiers() != _tuningOsdShortcutModifiers)
        {
            var fire = !_shortcutGestureCancelled;
            _shortcutGestureActive = false;
            _shortcutGestureCancelled = false;
            if (fire && _suppressNextShortcutPress)
            {
                fire = false;
                _suppressNextShortcutPress = false;
            }
            return fire;
        }
        return false;
    }

    private static bool UpdatePinGesture(int virtualKey, bool isDown, bool wasDown)
    {
        var shortcut = _pinOsdShortcut;
        var key = ShortcutKey(shortcut);
        if (shortcut == EncoderModifiers.None) return false;
        if (key != 0)
            return isDown && !wasDown && virtualKey == key
                && !HasOtherNonModifierKey(key)
                && WithShortcutKey(ReadCurrentModifiers(), key) == shortcut;
        var isModifier = IsModifierKey(virtualKey);
        if (!_pinGestureActive)
        {
            if (isModifier && isDown && !wasDown && !HasOtherNonModifierKey(0) && ReadCurrentModifiers() == shortcut)
            {
                _pinGestureActive = true;
                _pinGestureCancelled = false;
            }
            return false;
        }
        if (isDown && !wasDown && (!isModifier || ReadCurrentModifiers() != shortcut))
            _pinGestureCancelled = true;
        if (!isDown && wasDown && isModifier && ReadCurrentModifiers() != shortcut)
        {
            var fire = !_pinGestureCancelled;
            _pinGestureActive = _pinGestureCancelled = false;
            return fire;
        }
        return false;
    }

    private static bool UpdateCancelFramesGesture(int virtualKey, bool isDown, bool wasDown)
    {
        return UpdateSimpleShortcutGesture(_cancelFramesShortcut, ref _cancelFramesGestureActive,
            ref _cancelFramesGestureCancelled, virtualKey, isDown, wasDown);
    }

    private static bool UpdateSimpleShortcutGesture(EncoderModifiers shortcut, ref bool active, ref bool cancelled,
        int virtualKey, bool isDown, bool wasDown)
    {
        var key = ShortcutKey(shortcut);
        if (shortcut == EncoderModifiers.None) return false;
        if (key != 0)
            return isDown && !wasDown && virtualKey == key
                && !HasOtherNonModifierKey(key)
                && WithShortcutKey(ReadCurrentModifiers(), key) == shortcut;

        var isModifier = IsModifierKey(virtualKey);
        if (!active)
        {
            if (isModifier && isDown && !wasDown && !HasOtherNonModifierKey(0)
                && ReadCurrentModifiers() == shortcut)
            {
                active = true;
                cancelled = false;
            }
            return false;
        }
        if (isDown && !wasDown && (!isModifier || ReadCurrentModifiers() != shortcut))
            cancelled = true;
        if (!isDown && wasDown && isModifier && ReadCurrentModifiers() != shortcut)
        {
            var fire = !cancelled;
            active = cancelled = false;
            return fire;
        }
        return false;
    }

    private static bool HasOtherNonModifierKey(int key)
    {
        for (var candidate = 0x08; candidate <= 0xFE; candidate++)
        {
            if (candidate == key || candidate is VirtualKeyShift or VirtualKeyControl or VirtualKeyAlt
                || IsModifierKey(candidate))
                continue;
            if (KeyDownStates[candidate]) return true;
        }
        return false;
    }

    private static EncoderModifiers ReadCurrentModifiers()
    {
        var modifiers = EncoderModifiers.None;
        if (KeyDownStates[VirtualKeyLeftShift] || KeyDownStates[VirtualKeyRightShift])
            modifiers |= EncoderModifiers.Shift;
        if (KeyDownStates[VirtualKeyLeftControl] || KeyDownStates[VirtualKeyRightControl])
            modifiers |= EncoderModifiers.Control;
        if (KeyDownStates[VirtualKeyLeftAlt])
            modifiers |= EncoderModifiers.Alt;
        if (KeyDownStates[VirtualKeyRightAlt])
            modifiers |= EncoderModifiers.AltGr;
        if (KeyDownStates[VirtualKeyLeftWindows] || KeyDownStates[VirtualKeyRightWindows])
            modifiers |= EncoderModifiers.Windows;
        return modifiers;
    }

    private static EncoderModifiers ReadModifier(int virtualKey) => virtualKey switch
    {
        VirtualKeyLeftShift or VirtualKeyRightShift => EncoderModifiers.Shift,
        VirtualKeyLeftControl or VirtualKeyRightControl => EncoderModifiers.Control,
        VirtualKeyLeftAlt => EncoderModifiers.Alt,
        VirtualKeyRightAlt => EncoderModifiers.AltGr,
        VirtualKeyLeftWindows or VirtualKeyRightWindows => EncoderModifiers.Windows,
        _ => EncoderModifiers.None
    };

    private static bool IsModifierKey(int virtualKey) =>
        virtualKey is VirtualKeyLeftShift or VirtualKeyRightShift
            or VirtualKeyLeftControl or VirtualKeyRightControl
            or VirtualKeyLeftAlt or VirtualKeyRightAlt
            or VirtualKeyLeftWindows or VirtualKeyRightWindows;

    internal static void Resynchronize()
    {
        var ended = false;
        lock (Gate)
        {
            if (_topLevel is not null)
            {
                RegisterSessionNotificationsLocked();
                if (!_isRegistered)
                    TryRegisterRawInputLocked("window activation");
            }
            if (_isRegistered)
            {
                ReadInitialState();
                if (_shortcutGestureActive && ReadCurrentModifiers() != _tuningOsdShortcutModifiers)
                {
                    ended = !_shortcutGestureCancelled;
                    _shortcutGestureActive = false;
                    _shortcutGestureCancelled = false;
                    _suppressNextShortcutPress = false;
                }
            }
        }
        if (ended)
            TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    internal static void Attach(TopLevel topLevel)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var platformHandle = topLevel.TryGetPlatformHandle();
        if (platformHandle?.HandleDescriptor != "HWND")
            return;

        lock (Gate)
        {
            if (ReferenceEquals(_topLevel, topLevel))
            {
                RegisterSessionNotificationsLocked();
                if (!_isRegistered)
                    TryRegisterRawInputLocked("window attachment retry");
                return;
            }

            DetachLocked();
            ReadInitialState();

            _windowProcedureHook = OnWindowMessage;
            Win32Properties.AddWndProcHookCallback(topLevel, _windowProcedureHook);
            _topLevel = topLevel;
            _targetWindowHandle = platformHandle.Handle;
            RegisterSessionNotificationsLocked();
            TryRegisterRawInputLocked("window attachment");
        }
    }

    internal static void Detach(TopLevel topLevel)
    {
        var ended = false;
        lock (Gate)
        {
            if (ReferenceEquals(_topLevel, topLevel))
            {
                ended = _shortcutGestureActive && !_shortcutGestureCancelled;
                DetachLocked();
            }
        }
        if (ended)
            TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    private static void DetachLocked()
    {
        if (_topLevel is not null)
        {
            if (_isRegistered)
            {
                var device = new RawInputDevice
                {
                    UsagePage = 0x01,
                    Usage = 0x06,
                    Flags = RawInputRemove,
                    Target = IntPtr.Zero
                };
                Marshal.SetLastPInvokeError(0);
                if (!RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
                    Trace.TraceError($"Unable to unregister background keyboard input: {new Win32Exception(Marshal.GetLastPInvokeError())}");
            }

            if (_sessionNotificationsRegistered)
            {
                Marshal.SetLastPInvokeError(0);
                if (!WTSUnRegisterSessionNotification(_targetWindowHandle))
                    Trace.TraceError($"Unable to unregister Windows session notifications: {new Win32Exception(Marshal.GetLastPInvokeError())}");
            }
            if (_windowProcedureHook is not null)
                Win32Properties.RemoveWndProcHookCallback(_topLevel, _windowProcedureHook);
        }

        _topLevel = null;
        _targetWindowHandle = IntPtr.Zero;
        _windowProcedureHook = null;
        _isRegistered = false;
        _sessionNotificationsRegistered = false;
        _shortcutGestureActive = false;
        _shortcutGestureCancelled = false;
        _pinGestureActive = _pinGestureCancelled = false;
        _hudPinGestureActive = _hudPinGestureCancelled = false;
        _pinInputActive = false;
        _altGrSyntheticControl = false;
        PendingRawKeys.Clear();
        _rawKeyTimer?.Stop();
        Array.Clear(KeyDownStates);
    }

    private static IntPtr OnWindowMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam,
        ref bool handled)
    {
        if (message == WmInput)
        {
            try
            {
                ProcessRawKeyboardInput(lParam);
            }
            catch (Exception exception)
            {
                Trace.TraceError($"Unable to process background keyboard input: {exception}");
            }
        }
        else if (message == WmWtsSessionChange)
        {
            var sessionEvent = unchecked((ulong)(long)wParam);
            if (sessionEvent is WtsConsoleConnect or WtsConsoleDisconnect
                or WtsRemoteConnect or WtsRemoteDisconnect
                or WtsSessionLogon or WtsSessionLogoff
                or WtsSessionLock or WtsSessionUnlock)
                RestoreKeyboardInput($"Windows session change {sessionEvent}");
        }
        else if (message == WmPowerBroadcast
            && (wParam.ToInt64() == PowerResumeAutomatic
                || wParam.ToInt64() == PowerResumeCritical
                || wParam.ToInt64() == PowerResumeSuspend))
        {
            RestoreKeyboardInput($"Windows power resume {wParam.ToInt64()}");
        }

        return IntPtr.Zero;
    }

    private static void RegisterSessionNotificationsLocked()
    {
        if (_sessionNotificationsRegistered || _targetWindowHandle == IntPtr.Zero)
            return;

        Marshal.SetLastPInvokeError(0);
        if (!WTSRegisterSessionNotification(_targetWindowHandle, WtsNotifyForThisSession))
        {
            Trace.TraceError($"Unable to register Windows session notifications: {new Win32Exception(Marshal.GetLastPInvokeError())}");
            return;
        }

        _sessionNotificationsRegistered = true;
        Trace.TraceInformation("Registered Windows session notifications for background keyboard input.");
    }

    private static bool TryRegisterRawInputLocked(string reason)
    {
        if (_topLevel is null || _targetWindowHandle == IntPtr.Zero)
            return false;

        Trace.TraceInformation($"Attempting to restore background keyboard input after {reason}.");
        var device = new RawInputDevice
        {
            UsagePage = 0x01,
            Usage = 0x06,
            Flags = RawInputSink,
            Target = _targetWindowHandle
        };
        Marshal.SetLastPInvokeError(0);
        if (!RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            Trace.TraceError($"Unable to register background keyboard input after {reason}: {new Win32Exception(Marshal.GetLastPInvokeError())}");
            return false;
        }

        _isRegistered = true;
        Trace.TraceInformation($"Successfully registered background keyboard input after {reason}.");
        return true;
    }

    private static bool TryRestoreRawInputLocked(string reason)
    {
        if (_topLevel is null || _targetWindowHandle == IntPtr.Zero)
            return false;

        if (_isRegistered)
        {
            var removeDevice = new RawInputDevice
            {
                UsagePage = 0x01,
                Usage = 0x06,
                Flags = RawInputRemove,
                Target = IntPtr.Zero
            };
            Marshal.SetLastPInvokeError(0);
            if (!RegisterRawInputDevices(new[] { removeDevice }, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
            {
                Trace.TraceWarning($"Unable to clear stale background keyboard input after {reason}: " +
                                   $"{new Win32Exception(Marshal.GetLastPInvokeError())}");
            }
            _isRegistered = false;
        }

        return TryRegisterRawInputLocked(reason);
    }

    private static void RefreshSessionNotificationsLocked(string reason)
    {
        if (_targetWindowHandle == IntPtr.Zero)
            return;

        if (_sessionNotificationsRegistered)
        {
            Marshal.SetLastPInvokeError(0);
            if (!WTSUnRegisterSessionNotification(_targetWindowHandle))
            {
                Trace.TraceWarning($"Unable to refresh Windows session notifications after {reason}: " +
                                   $"{new Win32Exception(Marshal.GetLastPInvokeError())}");
            }
            _sessionNotificationsRegistered = false;
        }

        RegisterSessionNotificationsLocked();
    }

    private static void RestoreKeyboardInput(string reason)
    {
        var ended = false;
        lock (Gate)
        {
            if (_topLevel is null)
                return;

            var timestamp = Environment.TickCount64;
            if (timestamp - _lastKeyboardRestoreTimestamp < 750)
                return;
            _lastKeyboardRestoreTimestamp = timestamp;

            Trace.TraceInformation($"Restoring background keyboard input after {reason}.");
            ended = _shortcutGestureActive && !_shortcutGestureCancelled;
            _shortcutGestureActive = _shortcutGestureCancelled = false;
            _suppressNextShortcutPress = false;
            _pinGestureActive = _pinGestureCancelled = false;
            _cancelFramesGestureActive = _cancelFramesGestureCancelled = false;
            _sendCallsignGestureActive = _sendCallsignGestureCancelled = false;
            _hudPinGestureActive = _hudPinGestureCancelled = false;
            _altGrSyntheticControl = false;
            PendingRawKeys.Clear();
            _rawKeyTimer?.Stop();

            RefreshSessionNotificationsLocked(reason);
            TryRestoreRawInputLocked(reason);
            ReadInitialState();
        }

        if (ended)
            TuningOsdShortcutHoldChanged?.Invoke(false);
    }

    private static void ProcessRawKeyboardInput(IntPtr rawInputHandle)
    {
        var headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        uint size = 0;
        Marshal.SetLastPInvokeError(0);
        if (GetRawInputData(rawInputHandle, RawInput, IntPtr.Zero, ref size, headerSize) == uint.MaxValue)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        var minimumSize = headerSize + (uint)Marshal.SizeOf<RawKeyboard>();
        if (size < minimumSize)
            throw new InvalidDataException("The operating system returned an incomplete raw keyboard input report.");

        var buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            Marshal.SetLastPInvokeError(0);
            var bytesRead = GetRawInputData(rawInputHandle, RawInput, buffer, ref size, headerSize);
            if (bytesRead == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (bytesRead < minimumSize)
                throw new InvalidDataException("The operating system returned an incomplete raw keyboard input report.");

            var header = Marshal.PtrToStructure<RawInputHeader>(buffer);
            if (header.Type != RawKeyboardType)
                return;
            if (header.Size < minimumSize || header.Size > bytesRead)
                throw new InvalidDataException("The operating system returned an invalid raw keyboard input report size.");

            var keyboard = Marshal.PtrToStructure<RawKeyboard>(IntPtr.Add(buffer, (int)headerSize));
            var isDown = keyboard.Message is KeyDown or SystemKeyDown;
            if (!isDown && keyboard.Message is not (KeyUp or SystemKeyUp))
                return;

            var virtualKey = NormalizeVirtualKey(keyboard);
            if (virtualKey is >= 0 and < 256)
            {
                PendingRawKeys.Add((virtualKey, isDown, GetMessageTime()));
                if (_rawKeyTimer is null)
                {
                    _rawKeyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                    _rawKeyTimer.Tick += (_, _) => FlushRawKeys();
                }
                if (!_rawKeyTimer.IsEnabled) _rawKeyTimer.Start();
            }
        }

        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void FlushRawKeys()
    {
        _rawKeyTimer?.Stop();
        var events = PendingRawKeys.ToArray();
        PendingRawKeys.Clear();
        foreach (var item in events)
        {
            // Windows can insert a left Ctrl event with the same timestamp as right Alt.
            if (item.Key == VirtualKeyLeftControl && events.Any(other =>
                other.Key == VirtualKeyRightAlt && other.Down == item.Down && other.Time == item.Time))
            {
                lock (Gate)
                {
                    _altGrSyntheticControl = item.Down;
                    RefreshModifierAliases();
                }
                continue;
            }
            UpdateKeyState(item.Key, item.Down);
        }
    }

    private static int NormalizeVirtualKey(RawKeyboard keyboard)
    {
        var virtualKey = keyboard.VirtualKey;
        if (virtualKey == VirtualKeyShift)
        {
            var mappedKey = MapVirtualKey(keyboard.MakeCode, MapVirtualKeyScanCodeToVirtualKeyEx);
            if (mappedKey is VirtualKeyLeftShift or VirtualKeyRightShift)
                return (int)mappedKey;
        }
        else if (virtualKey == VirtualKeyControl)
        {
            return (keyboard.Flags & KeyboardE0) != 0 ? VirtualKeyRightControl : VirtualKeyLeftControl;
        }
        else if (virtualKey == VirtualKeyAlt)
        {
            return (keyboard.Flags & KeyboardE0) != 0 ? VirtualKeyRightAlt : VirtualKeyLeftAlt;
        }

        return virtualKey;
    }

    private static void ReadInitialState()
    {
        var physicalLeftControl = _isRegistered && KeyDownStates[VirtualKeyLeftControl];
        Array.Clear(KeyDownStates);
        for (var virtualKey = 0x08; virtualKey <= 0xFE; virtualKey++)
            KeyDownStates[virtualKey] = (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
        if (KeyDownStates[VirtualKeyRightAlt])
            KeyDownStates[VirtualKeyLeftControl] = physicalLeftControl;
        RefreshModifierAliases();
    }

    private static void SetKeyDown(int virtualKey, bool isDown)
    {
        KeyDownStates[virtualKey] = isDown;
        RefreshModifierAliases();
    }

    private static void RefreshModifierAliases()
    {
        KeyDownStates[VirtualKeyShift] =
            KeyDownStates[VirtualKeyLeftShift] || KeyDownStates[VirtualKeyRightShift];
        KeyDownStates[VirtualKeyControl] =
            KeyDownStates[VirtualKeyLeftControl] || KeyDownStates[VirtualKeyRightControl] || _altGrSyntheticControl;
        KeyDownStates[VirtualKeyAlt] =
            KeyDownStates[VirtualKeyLeftAlt] || KeyDownStates[VirtualKeyRightAlt];
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint deviceCount, uint structureSize);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr windowHandle, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr windowHandle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public UIntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboard
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VirtualKey;
        public uint Message;
        public uint ExtraInformation;
    }
}
