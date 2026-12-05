using GDM.Models;

namespace GDM.Services.Abstractions;

public enum SonyLedApplyResult
{
    Applied,
    UnsupportedDevice,
    Failed
}

public interface ISonyControllerLedService
{
    string? LastFailureDetail { get; }

    /// <param name="force">
    /// Si es true, escribe el reporte aunque coincida con el último aplicado.
    /// Se usa en el refresco periódico: el mando puede perder el estado del
    /// LED (reconexión, suspensión, paquete descartado) y hay que re-afirmarlo.
    /// </param>
    /// <param name="animationFrame">
    /// Si es true, el reporte se envía una sola vez (frames de animación de
    /// efectos de LED). La redundancia triple de Bluetooth queda reservada
    /// para cambios puntuales de color.
    /// </param>
    Task<SonyLedApplyResult> TrySetLightBarAsync(
        ConnectedGamepad device,
        byte red,
        byte green,
        byte blue,
        byte brightness,
        int? playerNumber,
        bool force = false,
        bool animationFrame = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Envía los efectos de gatillo adaptativo al DualSense físico.
    /// Cada canal no nulo habilita su grupo en validFlag0; un canal nulo deja
    /// ese gatillo sin tocar (el efecto previo persiste en el mando). Para
    /// apagar un gatillo hay que enviar un canal con Mode = 0x05 (Off).
    /// Solo aplica a DualSense (USB y Bluetooth).
    /// </summary>
    Task<SonyLedApplyResult> TrySetAdaptiveTriggersAsync(
        ConnectedGamepad device,
        AdaptiveTriggerChannel? left,
        AdaptiveTriggerChannel? right,
        CancellationToken cancellationToken = default);
}
