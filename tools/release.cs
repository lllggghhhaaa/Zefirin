// Signs releases. Servers install only what was signed with this key, so it must never be on GitHub or in this folder.
//
//   dotnet run tools/release.cs key <file>              makes the key, once; the public half goes into the server
//   dotnet run tools/release.cs sign <tag> <file>       signs a draft that the release workflow made, and publishes it
//   dotnet run tools/release.cs sign-file <path> <file> only signs a release.json on this computer
#:property PublishAot=false
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

const string PublicKey = "src/Zefirin.Server/Updates/release-key.pem";

try
{
    switch (args)
    {
        case ["key", var path]:
            if (!File.Exists("Zefirin.slnx")) throw new InvalidOperationException("Start this in the folder of the repository.");
            if (File.Exists(path)) throw new InvalidOperationException($"{path} exists already.");
            if (File.Exists(PublicKey)) throw new InvalidOperationException($"{PublicKey} exists already. With another key, installed servers can't update themselves any more. Delete it first if you want that.");
            if (!Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.GetFullPath(path)).StartsWith("..") && !Path.IsPathRooted(Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.GetFullPath(path))))
                throw new InvalidOperationException("Choose a file outside of the repository.");
            var password = Password("New password for the key: ");
            if (password.Length < 12) throw new InvalidOperationException("Use at least 12 characters.");
            if (Password("Again: ") != password) throw new InvalidOperationException("They are not the same.");
            using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var file = new StreamWriter(path, options)) file.Write(key.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000)));
                File.WriteAllText(PublicKey, key.ExportSubjectPublicKeyInfoPem() + "\n");
            }

            Console.WriteLine($"""
                The key is in {path}. Keep a copy of it and of its password: without them, no server can be updated from the dashboard any more.
                Commit {PublicKey}.
                """);
            return 0;

        case ["sign", var tag, var path]:
            var folder = Directory.CreateTempSubdirectory("zefirin-release-").FullName;
            try
            {
                Run("gh", "release", "download", tag, "--pattern", "release.json", "--dir", folder);
                var manifest = Path.Combine(folder, "release.json");
                Console.WriteLine($"{File.ReadAllText(manifest)}\nBuilt by the workflow from commit {Run("git", "rev-list", "-n", "1", tag).Trim()}.");
                if (!File.ReadAllText(manifest).Contains($"\"version\": \"{tag.TrimStart('v')}\"")) throw new InvalidOperationException($"This is not version {tag.TrimStart('v')}.");
                Console.Write("Sign and publish it? [y/N] ");
                if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes")) return 1;
                Run("gh", "release", "upload", tag, Sign(manifest, path), "--clobber");
                Run("gh", "release", "edit", tag, "--draft=false");
                Console.WriteLine("It is published. Servers find it from now on.");
                return 0;
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }

        case ["sign-file", var manifest, var path]:
            Console.WriteLine(Sign(manifest, path));
            return 0;

        default:
            Console.Error.WriteLine("Use: key <file> | sign <tag> <file> | sign-file <release.json> <file>");
            return 1;
    }
}
catch (Exception e) when (e is InvalidOperationException or IOException or CryptographicException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static string Sign(string manifest, string path)
{
    using var key = ECDsa.Create();
    key.ImportFromEncryptedPem(File.ReadAllText(path), Password("Password of the key: "));
    if (File.Exists(PublicKey) && File.ReadAllText(PublicKey).Trim() != key.ExportSubjectPublicKeyInfoPem().Trim()) throw new InvalidOperationException($"This key does not belong to {PublicKey}.");
    File.WriteAllText(manifest + ".sig", Convert.ToBase64String(key.SignData(File.ReadAllBytes(manifest), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    return manifest + ".sig";
}

static string Run(string program, params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} failed.");
}

// Not shown while typing, and never an argument, as those end up in the shell's history.
static string Password(string question)
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    Console.Write(question);
    var typed = new StringBuilder();
    while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
    {
        if (key.Key != ConsoleKey.Backspace) typed.Append(key.KeyChar);
        else if (typed.Length > 0) typed.Length--;
    }

    Console.WriteLine();
    return typed.ToString();
}
