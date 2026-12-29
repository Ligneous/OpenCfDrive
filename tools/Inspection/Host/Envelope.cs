#if MANAGED
using System.Security.Cryptography;

internal static class Envelope
{
    private static readonly string Key = Path.Combine(Scope.Home,"Private","key.dpapi");
    internal static void Initialize()
    {
        using var rsa = RSA.Create(3072);
        byte[] raw = rsa.ExportPkcs8PrivateKey();
        try
        {
            InspectionService.WriteOnce(Key,ProtectedData.Protect(raw,null,DataProtectionScope.CurrentUser));
            InspectionService.WriteOnce(Path.Combine(Scope.Home,"Private","public.der"),rsa.ExportSubjectPublicKeyInfo());
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static byte[] Open(byte[] input)
    {
        using var rsa = RSA.Create();
        byte[] raw=ProtectedData.Unprotect(File.ReadAllBytes(Key),null,DataProtectionScope.CurrentUser);
        try
        {
            rsa.ImportPkcs8PrivateKey(raw,out var n);
            if(n!=raw.Length) throw new CryptographicException();
            return rsa.Decrypt(input,RSAEncryptionPadding.OaepSHA256);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }
}
#endif
