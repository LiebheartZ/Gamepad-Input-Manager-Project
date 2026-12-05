using System.Runtime.InteropServices;
using System.Text;

namespace GDM.Services;

/// <summary>
/// Cuando SDL reporta una ruta que no es una interfaz de dispositivo
/// (por ejemplo "XInput#0" para mandos Xbox gestionados por el driver XInput
/// de SDL3), resuelve la ruta HID real del mismo dispositivo físico
/// enumerando las interfaces HID presentes y filtrando por VID/PID.
/// Así DevicePath sigue siendo una ruta \\?\HID#... utilizable por HidHide,
/// el reinicio PnP y la sonda de batería.
/// </summary>
internal static class HidDevicePathResolver
{
    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;

    private static readonly Guid HidClassGuid = new("4D1E55B2-F16F-11CF-88CB-001111000030");

    // PIDs de producto de mandos Xbox One/Series (USB) cuyo interfaz XInput
    // se expone con el driverPid 0x02FF en lugar del PID de producto. SDL
    // reporta el PID de producto (p. ej. 0B12 para Series), así que hay que
    // reintentar la búsqueda con 0x02FF cuando el PID exacto no aparece.
    private static readonly HashSet<int> XboxGipProductIds = new()
    {
        0x02EA, 0x02E1, 0x02E3, 0x02E4, 0x0B05, 0x0B12
    };

    private const int XboxGipXInputInterfacePid = 0x02FF;

    // PID de producto XUSB con el que Windows/SDL reporta un mando Xbox 360
    // (o cualquier mando visto por el driver XInput) antes de resolver su
    // interfaz HID real.
    private const int XboxXusbProductId = 0x028E;

    /// <summary>
    /// PIDs de interfaz bajo los que puede reportarse un mando Xbox mientras
    /// SDL aún lo ve por XInput: el PID XUSB del 360, el driverPid 0x02FF de
    /// los GIP One/Series y los PID de producto GIP conocidos.
    /// </summary>
    internal static bool IsXboxXInputInterfaceProductId(int productId) =>
        productId == XboxXusbProductId ||
        productId == XboxGipXInputInterfacePid ||
        XboxGipProductIds.Contains(productId);

    /// <summary>
    /// Devuelve la primera ruta de interfaz HID que contiene el VID/PID dado,
    /// o null si no hay ninguna o la enumeración falla.
    /// </summary>
    public static string? ResolveByVidPid(int vendorId, int productId)
    {
        if (vendorId <= 0 || vendorId > 0xFFFF || productId <= 0 || productId > 0xFFFF)
        {
            return null;
        }

        string? result = ResolveByVidPidExact(vendorId, productId);
        if (result is null &&
            vendorId == 0x045E &&
            XboxGipProductIds.Contains(productId))
        {
            result = ResolveByVidPidExact(vendorId, XboxGipXInputInterfacePid);
        }

        return result;
    }

    /// <summary>
    /// Devuelve todas las rutas de interfaz HID que pertenecen a dispositivos
    /// virtuales HIDMaestro (la ruta contiene el token "HIDMAESTRO"). Se usa
    /// para etiquetar la ruta exacta de cada mando virtual al crearlo.
    /// </summary>
    public static IReadOnlyList<string> EnumerateHidMaestroPaths()
    {
        var matches = new List<string>();
        foreach (string path in EnumerateHidInterfacePaths())
        {
            if (path.Contains("HIDMAESTRO", StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(path);
            }
        }

        return matches;
    }

    private static string? ResolveByVidPidExact(int vendorId, int productId)
    {
        var matches = new List<string>();

        foreach (string path in EnumerateHidInterfacePaths())
        {
            if (PathMatchesVidPid(path, vendorId, productId))
            {
                matches.Add(path);
            }
        }

        if (matches.Count == 0)
        {
            return null;
        }

        // Preferir la colección de gamepad (IG_00) cuando el dispositivo
        // expone varias interfaces HID con el mismo VID/PID.
        return matches
            .OrderBy(path => path.Contains("&IG_00", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    /// <summary>
    /// Devuelve true si la ruta contiene el token VID_xxxx del fabricante.
    /// </summary>
    public static bool PathMatchesVendorId(string path, int vendorId) =>
        vendorId > 0 &&
        path.Contains($"VID_{vendorId:X4}", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Devuelve true si la ruta contiene los tokens VID_xxxx y PID_xxxx del
    /// dispositivo (con el alias 0x02FF para interfaces XInput de mandos Xbox).
    /// </summary>
    public static bool PathMatchesVidPid(string path, int vendorId, int productId)
    {
        string vidToken = $"VID_{vendorId:X4}";
        if (!path.Contains(vidToken, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string pidToken = $"PID_{productId:X4}";
        if (path.Contains(pidToken, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return vendorId == 0x045E &&
            XboxGipProductIds.Contains(productId) &&
            path.Contains(
                $"PID_{XboxGipXInputInterfacePid:X4}",
                StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<string> EnumerateHidInterfacePaths()
    {
        IntPtr classGuidPtr = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.StructureToPtr(HidClassGuid, classGuidPtr, false);
            IntPtr infoSet = NativeMethods.SetupDiGetClassDevs(
                classGuidPtr,
                IntPtr.Zero,
                IntPtr.Zero,
                DigcfDeviceInterface | DigcfPresent);
            if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
            {
                yield break;
            }

            try
            {
                var interfaceData = new SpDeviceInterfaceData
                {
                    cbSize = Marshal.SizeOf<SpDeviceInterfaceData>()
                };

                for (uint index = 0; ; index++)
                {
                    if (!NativeMethods.SetupDiEnumDeviceInterfaces(
                            infoSet, IntPtr.Zero, classGuidPtr, index, ref interfaceData))
                    {
                        yield break;
                    }

                    if (GetInterfacePath(infoSet, ref interfaceData) is { } path)
                    {
                        yield return path;
                    }
                }
            }
            finally
            {
                NativeMethods.SetupDiDestroyDeviceInfoList(infoSet);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(classGuidPtr);
        }
    }

    private static string? GetInterfacePath(IntPtr infoSet, ref SpDeviceInterfaceData interfaceData)
    {
        _ = NativeMethods.SetupDiGetDeviceInterfaceDetail(
            infoSet,
            ref interfaceData,
            IntPtr.Zero,
            0,
            out uint requiredSize,
            IntPtr.Zero);
        if (requiredSize == 0)
        {
            return null;
        }

        IntPtr detailBuffer = Marshal.AllocHGlobal(checked((int)requiredSize));
        try
        {
            Marshal.WriteInt32(detailBuffer, IntPtr.Size == 8 ? 8 : 6);
            if (!NativeMethods.SetupDiGetDeviceInterfaceDetail(
                    infoSet,
                    ref interfaceData,
                    detailBuffer,
                    requiredSize,
                    out _,
                    IntPtr.Zero))
            {
                return null;
            }

            // SP_DEVICE_INTERFACE_DETAIL_DATA: DWORD cbSize seguido de la
            // ruta WCHAR. Probamos los dos offsets observados (4 y 8) y
            // aceptamos el que devuelve una ruta \\?\ válida.
            foreach (int offset in new[] { 4, IntPtr.Size })
            {
                string? candidate = Marshal.PtrToStringUni(
                    IntPtr.Add(detailBuffer, offset));
                if (candidate is not null &&
                    candidate.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate.TrimEnd('\0');
                }
            }

            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(detailBuffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    private static class NativeMethods
    {
        [DllImport("setupapi.dll", SetLastError = true)]
        internal static extern IntPtr SetupDiGetClassDevs(
            IntPtr classGuid,
            IntPtr enumerator,
            IntPtr parent,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet,
            IntPtr deviceInfoData,
            IntPtr interfaceClassGuid,
            uint memberIndex,
            ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetail(
            IntPtr deviceInfoSet,
            ref SpDeviceInterfaceData deviceInterfaceData,
            IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize,
            out uint requiredSize,
            IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    }
}
