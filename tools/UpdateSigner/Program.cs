using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace UpdateSigner;

/// <summary>
/// Build-time helper for the in-app update check. <c>keygen</c> makes the signing key pair once and
/// <c>sign</c> writes a detached signature next to a release file, <c>verify</c> checks that signature
/// against the public key compiled into the app. Only the BCL is used. The private key is read here
/// and nowhere else, and it is never printed.
/// </summary>
internal static class Program
{
    private const string KeyEnvironmentVariable = "AIUSAGE_SIGNING_KEY";

    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"UpdateSigner: {ex.Message}");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length == 0)
            return Usage();

        if (args[0] == "verify")
        {
            var publicKeyPath = TakeOption(ref args, "--pubkey");
            return args.Length == 2 && publicKeyPath is not null ? Verify(publicKeyPath, args[1]) : Usage();
        }

        var keyPath = TakeOption(ref args, "--key") ?? Environment.GetEnvironmentVariable(KeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            Console.Error.WriteLine($"UpdateSigner: no key path (pass --key <path> or set {KeyEnvironmentVariable}).");
            return 2;
        }

        switch (args[0])
        {
            case "keygen":
                var csPath = TakeOption(ref args, "--out-cs");
                return KeyGen(keyPath, csPath);
            case "sign" when args.Length == 2:
                return Sign(keyPath, args[1]);
            default:
                return Usage();
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: UpdateSigner keygen [--key <pem>] [--out-cs <UpdatePublicKey.cs>]");
        Console.Error.WriteLine("       UpdateSigner sign [--key <pem>] <file>");
        Console.Error.WriteLine("       UpdateSigner verify --pubkey <UpdatePublicKey.cs> <file>");
        Console.Error.WriteLine($"The key path may also come from {KeyEnvironmentVariable}.");
        return 2;
    }

    /// <summary>Removes <paramref name="name"/> and its value from <paramref name="args"/> and returns
    /// the value, or null when the option is absent.</summary>
    private static string? TakeOption(ref string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0 || index + 1 >= args.Length)
            return null;

        var value = args[index + 1];
        args = [.. args.Where((_, i) => i != index && i != index + 1)];
        return value;
    }

    private static int KeyGen(string keyPath, string? publicKeyCsPath)
    {
        if (File.Exists(keyPath))
        {
            Console.Error.WriteLine("UpdateSigner: a key file already exists at that path; it is never overwritten.");
            return 1;
        }

        // The public key file is checked and written first and the private key last: a bad --out-cs
        // path must not leave a private key behind whose public half was never saved (the next run
        // refuses to overwrite it).
        if (publicKeyCsPath is not null)
        {
            var csDirectory = Path.GetDirectoryName(Path.GetFullPath(publicKeyCsPath));
            if (!string.IsNullOrEmpty(csDirectory) && !Directory.Exists(csDirectory))
            {
                Console.Error.WriteLine("UpdateSigner: the folder of the --out-cs file does not exist; no key was made.");
                return 1;
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

        // The source keeps its old content until the private key is on disk: when that fails, the old
        // file (or its absence) is put back, so the source never holds a public key without its private half.
        byte[]? previousSource = null;
        if (publicKeyCsPath is not null)
        {
            if (File.Exists(publicKeyCsPath))
                previousSource = File.ReadAllBytes(publicKeyCsPath);
            File.WriteAllText(publicKeyCsPath, PublicKeySource(publicKey));
        }

        var privateFileCreated = false;
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(keyPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // CreateNew: fails if another process made the file in the meantime, instead of replacing it.
            using var stream = CreatePrivateFile(keyPath);
            privateFileCreated = true;
            using var writer = new StreamWriter(stream);
            writer.Write(key.ExportPkcs8PrivateKeyPem());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"UpdateSigner: the private key could not be written ({ex.Message}); no key was made.");
            if (privateFileCreated)
                TryDelete(keyPath);
            if (publicKeyCsPath is not null)
                RestoreSource(publicKeyCsPath, previousSource);
            return 1;
        }

        Console.WriteLine(publicKey);
        return 0;
    }

    private static void RestoreSource(string path, byte[]? previous)
    {
        try
        {
            if (previous is null)
                File.Delete(path);
            else
                File.WriteAllBytes(path, previous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"UpdateSigner: {path} could not be restored ({ex.Message}); check it by hand.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"UpdateSigner: {path} could not be removed ({ex.Message}).");
        }
    }

    /// <summary>Creates the key file so that only the current user and SYSTEM can open it. On Windows
    /// the ACL is set at creation, with inheritance off, so the key is never readable by others.</summary>
    private static FileStream CreatePrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        var security = new System.Security.AccessControl.FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new UnauthorizedAccessException("The current user has no SID.");
        var system = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        foreach (var sid in new[] { user, system })
        {
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                sid, System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
        }

        return new FileInfo(path).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Write,
            FileShare.None, 4096, FileOptions.None, security);
    }

    private static string PublicKeySource(string publicKey) =>
        "namespace AiUsage.Services;\r\n\r\n"
        + "/// <summary>The public half of the update signing key (SubjectPublicKeyInfo, Base64). An update is\r\n"
        + "/// installed only when its detached signature verifies against this key.</summary>\r\n"
        + "internal static class UpdatePublicKey\r\n{\r\n"
        + $"    public const string Value = \"{publicKey}\";\r\n}}\r\n";

    /// <summary>Checks <c>&lt;file&gt;.sig</c> against the Base64 public key written in the app's
    /// <c>UpdatePublicKey.cs</c>. Exit 0 only for a signature that verifies; a missing signature, an
    /// unreadable key and a mismatch all fail, so a release signed with the wrong key stops the build.</summary>
    private static int Verify(string publicKeySourcePath, string file)
    {
        var match = Regex.Match(File.ReadAllText(publicKeySourcePath), @"Value\s*=\s*""([A-Za-z0-9+/=]+)""");
        if (!match.Success)
        {
            Console.Error.WriteLine("UpdateSigner: no public key found in the given source file.");
            return 1;
        }

        if (!File.Exists(file + ".sig"))
        {
            Console.Error.WriteLine($"UpdateSigner: no signature next to {Path.GetFileName(file)}.");
            return 1;
        }

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(match.Groups[1].Value), out _);
        var signature = Convert.FromBase64String(File.ReadAllText(file + ".sig").Trim());
        var valid = key.VerifyData(File.ReadAllBytes(file), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        if (!valid)
        {
            Console.Error.WriteLine($"UpdateSigner: the signature of {Path.GetFileName(file)} does not match the public key in the app. Wrong signing key?");
            return 1;
        }

        Console.WriteLine($"Verified {Path.GetFileName(file)}");
        return 0;
    }

    private static int Sign(string keyPath, string file)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(keyPath));

        var signature = key.SignData(File.ReadAllBytes(file), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        File.WriteAllText(file + ".sig", Convert.ToBase64String(signature));
        Console.WriteLine($"Signed {Path.GetFileName(file)}");
        return 0;
    }
}
