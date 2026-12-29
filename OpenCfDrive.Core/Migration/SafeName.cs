namespace OpenCfDrive.Core.Migration;

public static partial class MigrationPreflight
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    internal static bool ValidName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is '.' or ' ' || name.IndexOfAny(Invalid) >= 0)
            return false;
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }
}
