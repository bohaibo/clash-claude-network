using System.Security.Cryptography;
using NetworkManager.Core;
using NetworkManager.Core.Maintenance;

internal static class CredentialChecks
{
    // Distinguish a missing user DPAPI context from a vault regression.
    public static int Run()
    {
        try
        {
            byte[] test = ProtectedData.Protect("offline"u8.ToArray(), null, DataProtectionScope.CurrentUser);
            if (!ProtectedData.Unprotect(test, null, DataProtectionScope.CurrentUser).AsSpan().SequenceEqual("offline"u8)) return 1;
        }
        catch (CryptographicException error)
        {
            Console.WriteLine($"UNAVAILABLE Windows CurrentUser DPAPI (0x{error.HResult:X8}). No vault round-trip performed.");
            return 77;
        }
        var store = new LocalStore(Path.Combine(".local", "tests", Guid.NewGuid().ToString("N")));
        var password = new PasswordVault(store.Root, "offline-only", true);
        var token = new TokenVault(store.Root);
        const string sample = "offline-fixture-credential";
        try
        {
            password.Remember(sample, sample);
            token.Remember(sample);
            if (password.Recall() != sample || token.RecallOrNull() != sample) return 1;
        }
        finally { password.Forget(); token.Forget(); }
        if (token.Exists) return 1;
        Console.WriteLine("PASS Windows DPAPI password and token round-trip");
        return 0;
    }
}
