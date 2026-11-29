namespace WallhackTerminal.Protocol;

public sealed record Capabilities(
    bool CustomSleepTimer,
    bool SensorScanning,
    bool ButtonMapping,
    bool SensorRotation,
    bool KeyboardBindings,
    bool Macros,
    bool DynamicSensitivity,
    bool ScrollWheelMapping,
    bool KeyboardOnWheel)
{
    public static readonly Capabilities All = new(true, true, true, true, true, true, true, true, true);

    public static Capabilities For(FirmwareVersions? v) => v is null ? All : new(
        AtLeast(v, 51, 36, 48),
        AtLeast(v, 52, 36, 48),
        AtLeast(v, 53, 37, 52),
        AtLeast(v, 53, 37, 52),
        AtLeast(v, 57, 40, 53),
        AtLeast(v, 57, 40, 53),
        AtLeast(v, 57, 40, 53),
        AtLeast(v, 65, 41, 55),
        AtLeast(v, 66, 41, 55));

    static bool AtLeast(FirmwareVersions v, int mouse, int receiver, int nxp) =>
        v.Mouse >= mouse && v.Receiver >= receiver && v.ReceiverNxp >= nxp;
}
