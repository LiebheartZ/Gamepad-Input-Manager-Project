using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GDM.Services;

/// <summary>Información del proceso dueño de la ventana en primer plano.</summary>
internal sealed record ForegroundProcessInfo(
    int ProcessId,
    string? ExeName,
    string? ImagePath);

/// <summary>
/// Devuelve el nombre del ejecutable (.exe) de la ventana que está en primer
/// plano. Se usa para activar perfiles de remapeo automáticamente según el
/// juego o programa que el usuario tenga abierto.
/// </summary>
internal static class ForegroundProcessService
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static string? TryGetForegroundExeName() =>
        TryGetForegroundProcess()?.ExeName;

    public static ForegroundProcessInfo? TryGetForegroundProcess()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            GetWindowThreadProcessId(hwnd, out uint processId);
            if (processId == 0)
            {
                return null;
            }

            string? imagePath = TryQueryImagePath(processId);
            string? exeName = imagePath is null
                ? null
                : Path.GetFileName(imagePath);

            if (string.IsNullOrEmpty(exeName))
            {
                // Fallback: nombre del proceso sin la ruta completa.
                try
                {
                    using var process = Process.GetProcessById((int)processId);
                    string processName = process.ProcessName;
                    if (!string.IsNullOrEmpty(processName))
                    {
                        exeName = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            ? processName
                            : processName + ".exe";
                    }
                }
                catch
                {
                }
            }

            return new ForegroundProcessInfo((int)processId, exeName, imagePath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Texto de depuración con PID, exe y ruta completa.</summary>
    public static string DescribeForeground()
    {
        ForegroundProcessInfo? info = TryGetForegroundProcess();
        if (info is null)
        {
            return "(sin ventana en primer plano)";
        }

        return $"pid={info.ProcessId} exe=\"{info.ExeName ?? "(n/d)"}\" ruta=\"{info.ImagePath ?? "(n/d)"}\"";
    }

    private static string? TryQueryImagePath(uint processId)
    {
        IntPtr process = OpenProcess(
            ProcessQueryLimitedInformation, bInheritHandle: false, processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            int length = buffer.Capacity;
            if (!QueryFullProcessImageNameW(process, 0, buffer, ref length) ||
                length <= 0)
            {
                return null;
            }

            string path = buffer.ToString();
            return string.IsNullOrEmpty(path) ? null : path;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
