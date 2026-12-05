using System.Runtime.InteropServices;

namespace GDM.Services;

/// <summary>
/// Interop COM con la API Microsoft GameInput (v3). Permite leer botones de
/// sistema (Share/Guide) que ni XInput ni SDL exponen. La implementación vive
/// en GameInput.dll / GameInputRedist.dll del sistema; si no están, el
/// servicio queda deshabilitado sin afectar al resto de GDM.
/// </summary>
internal static class GameInputInterop
{
    internal const int KindGamepad = 0x00040000;
    internal const int KindController = 0x0000000E;
    internal const int SysBtnGuide = 0x00000001;
    internal const int SysBtnShare = 0x00000002;
    internal const int FocusBackgroundAll = 0x00000040 | 0x00000080 | 0x00000100;
    internal const int DeviceStatusConnected = 0x00000001;
    internal const int DeviceStatusAny = unchecked((int)0xFFFFFFFF);
    internal const int EnumerationAsync = 1;

    internal static readonly Guid IidIGameInput = new("20EFC1C7-5D9A-43BA-B26F-B807FA48609C");
    internal static readonly Guid IidIGameInputDevice = new("63E2F38B-A399-4275-8AE7-D4C6E524D12A");
    internal static readonly Guid IidIGameInputReading = new("C81C4CDE-ED1A-4631-A30F-C556A6241A1F");
    internal static readonly Guid IidIGameInputDispatcher = new("415EED2E-98CB-42C2-8F28-B94601074E31");

    [DllImport("GameInputRedist.dll", EntryPoint = "GameInputInitialize")]
    private static extern int GameInputInitializeRedist(IntPtr riid, out IntPtr ppv);

    [DllImport("GameInput.dll", EntryPoint = "GameInputInitialize")]
    private static extern int GameInputInitializeSystem(IntPtr riid, out IntPtr ppv);

    /// <summary>Devuelve el objeto IGameInput v3 o null si la API no está disponible.</summary>
    internal static IGameInputV3? TryInitialize()
    {
        IntPtr iidPtr = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.StructureToPtr(IidIGameInput, iidPtr, false);
            int hr = GameInputInitializeRedist(iidPtr, out IntPtr ppv);
            if (hr < 0 || ppv == IntPtr.Zero)
            {
                hr = GameInputInitializeSystem(iidPtr, out ppv);
            }

            if (hr < 0 || ppv == IntPtr.Zero)
            {
                return null;
            }

            var gameInput = (IGameInputV3)Marshal.GetObjectForIUnknown(ppv);
            Marshal.Release(ppv);
            return gameInput;
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or
            EntryPointNotFoundException or
            COMException or
            SEHException or
            InvalidCastException or
            InvalidComObjectException or
            MarshalDirectiveException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(iidPtr);
        }
    }

    internal static IGameInputDeviceV3 WrapDevice(IntPtr devicePtr) =>
        (IGameInputDeviceV3)Marshal.GetTypedObjectForIUnknown(
            devicePtr, typeof(IGameInputDeviceV3));

    internal static IGameInputReadingV3 WrapReading(IntPtr readingPtr) =>
        (IGameInputReadingV3)Marshal.GetTypedObjectForIUnknown(
            readingPtr, typeof(IGameInputReadingV3));
}

[ComImport, Guid("20EFC1C7-5D9A-43BA-B26F-B807FA48609C"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGameInputV3
{
    ulong GetCurrentTimestamp();
    [PreserveSig] int GetCurrentReading(int inputKind, IGameInputDeviceV3? device, out IntPtr reading);
    [PreserveSig] int GetNextReading(IntPtr referenceReading, int inputKind, IGameInputDeviceV3? device, out IntPtr reading);
    [PreserveSig] int GetPreviousReading(IntPtr referenceReading, int inputKind, IGameInputDeviceV3? device, out IntPtr reading);
    [PreserveSig] int RegisterReadingCallback(IGameInputDeviceV3? device, int inputKind, IntPtr context, IntPtr callbackFunc, out ulong callbackToken);
    [PreserveSig] int RegisterDeviceCallback(IGameInputDeviceV3? device, int inputKind, int statusFilter, int enumerationKind, IntPtr context, IntPtr callbackFunc, out ulong callbackToken);
    [PreserveSig] int RegisterSystemButtonCallback(IGameInputDeviceV3? device, int buttonFilter, IntPtr context, IntPtr callbackFunc, out ulong callbackToken);
    [PreserveSig] int RegisterKeyboardLayoutCallback(IGameInputDeviceV3? device, IntPtr context, IntPtr callbackFunc, out ulong callbackToken);
    void StopCallback(ulong callbackToken);
    int UnregisterCallback(ulong callbackToken);
    [PreserveSig] int CreateDispatcher(out IntPtr dispatcher);
    [PreserveSig] int FindDeviceFromId(IntPtr value, out IGameInputDeviceV3? device);
    [PreserveSig] int FindDeviceFromPlatformString([MarshalAs(UnmanagedType.LPWStr)] string value, out IGameInputDeviceV3? device);
    void SetFocusPolicy(int policy);
    [PreserveSig] int CreateAggregateDevice(int inputKind, out IntPtr deviceId);
    [PreserveSig] int DisableAggregateDevice(IntPtr deviceId);
}

[ComImport, Guid("63E2F38B-A399-4275-8AE7-D4C6E524D12A"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGameInputDeviceV3
{
    [PreserveSig] int GetDeviceInfo(out IntPtr info);
    [PreserveSig] int GetHapticInfo(IntPtr info);
    int GetDeviceStatus();
    [PreserveSig] int CreateForceFeedbackEffect(uint motorIndex, IntPtr parameters, out IntPtr effect);
    int IsForceFeedbackMotorPoweredOn(uint motorIndex);
    void SetForceFeedbackMotorGain(uint motorIndex, float masterGain);
    void SetRumbleState(IntPtr parameters);
    [PreserveSig] int DirectInputEscape(uint command, IntPtr bufferIn, uint bufferInSize, IntPtr bufferOut, uint bufferOutSize, out uint bufferOutSizeWritten);
    [PreserveSig] int CreateInputMapper(out IntPtr inputMapper);
    [PreserveSig] int GetExtraAxisCount(int inputKind, out uint extraAxisCount);
    [PreserveSig] int GetExtraButtonCount(int inputKind, out uint extraButtonCount);
    [PreserveSig] int GetExtraAxisIndexes(int inputKind, uint extraAxisCount, byte[] extraAxisIndexes);
    [PreserveSig] int GetExtraButtonIndexes(int inputKind, uint extraButtonCount, byte[] extraButtonIndexes);
    [PreserveSig] int CreateRawDeviceReport(uint reportId, int reportKind, out IntPtr report);
    [PreserveSig] int SendRawDeviceOutput(IntPtr report);
}

// Vtable completo de IGameInputReading v3 (18 métodos tras IUnknown).
[ComImport, Guid("C81C4CDE-ED1A-4631-A30F-C556A6241A1F"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGameInputReadingV3
{
    int GetInputKind();
    ulong GetTimestamp();
    [PreserveSig] int GetDevice(out IntPtr device);
    uint GetControllerAxisCount();
    [PreserveSig] uint GetControllerAxisState(uint stateArrayCount, [Out] float[] stateArray);
    uint GetControllerButtonCount();
    [PreserveSig] uint GetControllerButtonState(uint stateArrayCount, [Out] byte[] stateArray);
    uint GetControllerSwitchCount();
    [PreserveSig] uint GetControllerSwitchState(uint stateArrayCount, IntPtr stateArray);
    uint GetKeyCount();
    [PreserveSig] uint GetKeyState(uint stateArrayCount, IntPtr stateArray);
    int GetMouseState(IntPtr state);
    int GetSensorsState(IntPtr state);
    int GetArcadeStickState(IntPtr state);
    int GetFlightStickState(IntPtr state);
    int GetGamepadState(IntPtr state);
    int GetRacingWheelState(IntPtr state);
    [PreserveSig] int GetRawReport(out IntPtr report);
}

[ComImport, Guid("415EED2E-98CB-42C2-8F28-B94601074E31"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGameInputDispatcherV3
{
    int Dispatch(ulong quotaInMicroseconds);
    int OpenWaitHandle(out IntPtr waitHandle);
}

internal delegate void GameInputDeviceCallbackDelegate(
    ulong callbackToken, IntPtr context, IntPtr device, ulong timestamp,
    int currentStatus, int previousStatus);

internal delegate void GameInputSystemButtonCallbackDelegate(
    ulong callbackToken, IntPtr context, IntPtr device, ulong timestamp,
    int currentButtons, int previousButtons);
