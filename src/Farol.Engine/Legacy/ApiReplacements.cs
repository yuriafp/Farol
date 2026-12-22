namespace Farol.Engine.Legacy;

/// <summary>
/// An obsolete type whose parameterless constructor a factory of another type replaces without changing what the code
/// does. The id is the old type's name; the diagnostic is the one .NET's ObsoleteAttribute gives it, as a label.
/// </summary>
public sealed record ApiReplacement(string OldType, string NewType, string Diagnostic)
{
    public string Id => OldType[(OldType.LastIndexOf('.') + 1)..];

    /// <summary>The new type's name alone: "SHA256".</summary>
    public string NewName => NewType[(NewType.LastIndexOf('.') + 1)..];

    /// <summary>"new SHA256Managed() → SHA256.Create()".</summary>
    public override string ToString() => $"new {Id}() → {NewName}.Create()";
}

/// <summary>
/// The mechanical replacements dotnet_replace_api applies (spec 006, slice 8). Each one was confirmed against the
/// reference assemblies of net462, net48 and net10.0: both types exist on .NET Framework, and Create() exists on all of
/// them and is obsolete on none. RijndaelManaged is left out, since Aes only takes 128-bit blocks.
/// </summary>
public static class ApiReplacements
{
    private const string Cryptography = "System.Security.Cryptography.";
    private const string DerivedTypes = "SYSLIB0021";
    private const string RandomProvider = "SYSLIB0023";

    public static IReadOnlyList<ApiReplacement> All { get; } =
    [
        New("AesCryptoServiceProvider", "Aes"),
        New("AesManaged", "Aes"),
        New("DESCryptoServiceProvider", "DES"),
        New("MD5CryptoServiceProvider", "MD5"),
        New("RC2CryptoServiceProvider", "RC2"),
        New("RNGCryptoServiceProvider", "RandomNumberGenerator", RandomProvider),
        New("SHA1CryptoServiceProvider", "SHA1"),
        New("SHA1Managed", "SHA1"),
        New("SHA256CryptoServiceProvider", "SHA256"),
        New("SHA256Managed", "SHA256"),
        New("SHA384CryptoServiceProvider", "SHA384"),
        New("SHA384Managed", "SHA384"),
        New("SHA512CryptoServiceProvider", "SHA512"),
        New("SHA512Managed", "SHA512"),
        New("TripleDESCryptoServiceProvider", "TripleDES"),
    ];

    /// <summary>The entry that covers an API by its full name, the type itself or one of its members.</summary>
    public static ApiReplacement? For(string fullName)
    {
        ArgumentNullException.ThrowIfNull(fullName);
        return All.FirstOrDefault(e => fullName.StartsWith(e.OldType, StringComparison.Ordinal) && (fullName.Length == e.OldType.Length || fullName[e.OldType.Length] == '.'));
    }

    private static ApiReplacement New(string oldType, string newType, string diagnostic = DerivedTypes) => new(Cryptography + oldType, Cryptography + newType, diagnostic);
}
