using GDM.Models;

namespace GDM.Services.Abstractions;

public interface IVirtualGamepadService : IDisposable
{
    bool IsRunning { get; }
    IReadOnlyCollection<string> RunningDeviceKeys { get; }
    bool IsAdministrator { get; }
    string? SourceDeviceName { get; }
    bool IsRunningFor(string deviceKey);
    event Action<string, int, int>? RumbleReceived;
    /// <summary>Efectos de vibración de gatillo (adaptive triggers DualSense / impulse triggers Xbox) recibidos del host.</summary>
    event Action<string, VirtualTriggerEffect>? TriggerEffectReceived;
    /// <summary>Se dispara cuando una sesión virtual registra rutas que permiten identificar su dispositivo.</summary>
    event Action? VirtualParentageChanged;
    string? GetRunningVirtualGamepadType(string deviceKey);
    IReadOnlyCollection<(ushort VendorId, ushort ProductId)> GetRunningVirtualIdentities(
        string virtualGamepadType);
    bool IsVirtualDeviceConnected(string deviceKey);
    /// <summary>Dispositivo físico que alimenta la salida de este mando virtual (instantánea al iniciar la sesión).</summary>
    ConnectedGamepad? GetSourceDeviceForVirtualDevice(ConnectedGamepad virtualDevice);
    /// <summary>True si el dispositivo casa con una sesión virtual por evidencia fuerte (ruta registrada o identidad), sin respaldo ambiguo por VID/PID.</summary>
    bool IsConfirmedVirtualDevice(ConnectedGamepad device);
    GamepadInputSnapshot? TryGetVirtualOutputSnapshot(ConnectedGamepad virtualDevice);
    bool RebindDevice(string previousDeviceKey, ConnectedGamepad device);
    Task StartAsync(
        ConnectedGamepad device,
        string virtualGamepadType,
        CancellationToken cancellationToken = default);
    Task StartAsync(
        ConnectedGamepad device,
        GamepadInputSnapshot initialSnapshot,
        ControllerProfile? mappingProfile,
        string virtualGamepadType,
        CancellationToken cancellationToken = default);
    void SubmitInputSnapshot(ConnectedGamepad device, GamepadInputSnapshot snapshot);
    void SubmitInputSnapshot(
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? mappingProfile,
        IReadOnlyCollection<string>? additionalTargetButtons = null,
        int? motionIntervalMs = null);
    Task StopAsync(string deviceKey, CancellationToken cancellationToken = default);
    Task StopAllAsync(CancellationToken cancellationToken = default);
}
