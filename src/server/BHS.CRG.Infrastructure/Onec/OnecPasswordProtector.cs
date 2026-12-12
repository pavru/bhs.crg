using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecPasswordProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("BHS.CRG.OnecConnection.v1");

    public string Protect(string password) => _protector.Protect(password);

    public string? Unprotect(string? ciphertext)
    {
        if (ciphertext is null) return null;
        try { return _protector.Unprotect(ciphertext); }
        catch (CryptographicException) { return null; }
    }
}
