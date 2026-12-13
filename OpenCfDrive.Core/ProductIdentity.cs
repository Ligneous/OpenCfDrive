namespace OpenCfDrive.Core;

/// <summary>One identity per build, never selected from settings or environment at runtime.</summary>
public static class ProductIdentity
{
#if OPENCFDRIVE_CUSTOM
    public static bool IsCustom => true;
    public const string Key = "OpenCfDriveCustom";
    public const string Name = "OpenCfDrive Custom";
    public const string VariablePrefix = "OPENCFDRIVE_CUSTOM_";
    public static readonly Guid RootId = new("459ec454-1b1c-487a-bc08-e386ec44fa04");
    public static readonly Guid ProviderId = new("1dbb96eb-d264-4b2a-ade7-dc06210e7544");
#else
    public static bool IsCustom => false;
    public const string Key = "OpenCfDrive";
    public const string Name = Key;
    public const string VariablePrefix = "OPENCFDRIVE_";
    public static readonly Guid RootId = new("6f2a1f1e-6a4b-4f5b-9c2a-0d5d5c1b9e10");
    public static readonly Guid ProviderId = new("d022a580-8ff9-4d6f-9d87-2c0951d08246");
#endif
    public const string ServiceExe = Key + ".Service.exe";
    public const string AppId = Key + ".App";
    public const string InstallKey = @"Software\" + Key;
}
