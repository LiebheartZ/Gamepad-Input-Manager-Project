namespace GDM.Models;

public sealed record ControllerProfileMapping
{
    public Dictionary<string, string> ButtonMappings { get; init; } = [];
    public Dictionary<string, string> AxisMappings { get; init; } = [];
    public Dictionary<string, bool> AxisInversions { get; init; } = [];
    public Dictionary<string, double> DeadZones { get; init; } = [];
    /// <summary>Escala del movimiento del ratón inyectado (px por tick a deflexión total).</summary>
    public double MouseMoveSensitivity { get; init; } = 3d;
}
