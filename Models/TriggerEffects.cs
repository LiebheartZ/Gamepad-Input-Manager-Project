namespace GDM.Models;

/// <summary>
/// Canal de gatillo adaptativo de DualSense: byte de modo seguido de hasta
/// 10 bytes de parámetros, tal cual llega en el informe de salida HID
/// (campos rightTriggerEffect/leftTriggerEffect del perfil HIDMaestro).
/// </summary>
public sealed record AdaptiveTriggerChannel(byte Mode, byte[] Parameters);

/// <summary>
/// Efectos de vibración de gatillo recibidos desde el mando virtual.
/// Los campos DualSense y Xbox son excluyentes en la práctica: un mando
/// virtual DualSense produce Adaptive*, uno Xbox produce Impulse*.
/// </summary>
public sealed record VirtualTriggerEffect(
    AdaptiveTriggerChannel? LeftAdaptive = null,
    AdaptiveTriggerChannel? RightAdaptive = null,
    float? LeftImpulse = null,
    float? RightImpulse = null)
{
    public bool HasAny =>
        LeftAdaptive is not null || RightAdaptive is not null ||
        LeftImpulse is not null || RightImpulse is not null;
}

/// <summary>
/// Fábricas de bloques de efecto DualSense (modo + 10 parámetros) con la
/// codificación documentada del protocolo: zonas 0-9 de recorrido, fuerza
/// 3 bits por zona, máscara de zonas activas en los parámetros 0-1.
/// </summary>
public static class AdaptiveTriggerEffects
{
    public const byte ModeOff = 0x05;
    public const byte ModeFeedback = 0x21;
    public const byte ModeWeapon = 0x25;
    public const byte ModeVibration = 0x26;

    public static AdaptiveTriggerChannel Off { get; } =
        new(ModeOff, new byte[10]);

    /// <summary>Resistencia constante desde <paramref name="position"/> hasta el final.</summary>
    public static AdaptiveTriggerChannel Feedback(int position, int strength)
    {
        position = Math.Clamp(position, 0, 9);
        strength = Math.Clamp(strength, 0, 8);
        if (strength == 0)
        {
            return Off;
        }

        byte forceValue = (byte)((strength - 1) & 0x07);
        uint forceZones = 0;
        ushort activeZones = 0;
        for (int i = position; i < 10; i++)
        {
            forceZones |= (uint)forceValue << (3 * i);
            activeZones |= (ushort)(1 << i);
        }

        return new AdaptiveTriggerChannel(
            ModeFeedback,
            PackZones(activeZones, forceZones, frequency: 0));
    }

    /// <summary>Resistencia entre start y end con salto al liberarse (gatillo de arma).</summary>
    public static AdaptiveTriggerChannel Weapon(int start, int end, int strength)
    {
        start = Math.Clamp(start, 2, 7);
        end = Math.Clamp(end, start + 1, 8);
        strength = Math.Clamp(strength, 0, 8);
        if (strength == 0)
        {
            return Off;
        }

        ushort zones = (ushort)((1 << start) | (1 << end));
        byte[] parameters = new byte[10];
        parameters[0] = (byte)(zones & 0xFF);
        parameters[1] = (byte)(zones >> 8);
        parameters[2] = (byte)(strength - 1);
        return new AdaptiveTriggerChannel(ModeWeapon, parameters);
    }

    /// <summary>Vibración del gatillo desde <paramref name="position"/> en adelante.</summary>
    public static AdaptiveTriggerChannel Vibration(
        int position,
        int amplitude,
        int frequency)
    {
        position = Math.Clamp(position, 0, 9);
        amplitude = Math.Clamp(amplitude, 0, 8);
        frequency = Math.Clamp(frequency, 0, 255);
        if (amplitude == 0 || frequency == 0)
        {
            return Off;
        }

        byte strengthValue = (byte)((amplitude - 1) & 0x07);
        uint amplitudeZones = 0;
        ushort activeZones = 0;
        for (int i = position; i < 10; i++)
        {
            amplitudeZones |= (uint)strengthValue << (3 * i);
            activeZones |= (ushort)(1 << i);
        }

        return new AdaptiveTriggerChannel(
            ModeVibration,
            PackZones(activeZones, amplitudeZones, frequency));
    }

    private static byte[] PackZones(ushort activeZones, uint forceZones, int frequency)
    {
        var parameters = new byte[10];
        parameters[0] = (byte)(activeZones & 0xFF);
        parameters[1] = (byte)(activeZones >> 8);
        parameters[2] = (byte)(forceZones & 0xFF);
        parameters[3] = (byte)((forceZones >> 8) & 0xFF);
        parameters[4] = (byte)((forceZones >> 16) & 0xFF);
        parameters[5] = (byte)((forceZones >> 24) & 0xFF);
        parameters[8] = (byte)frequency;
        return parameters;
    }
}
