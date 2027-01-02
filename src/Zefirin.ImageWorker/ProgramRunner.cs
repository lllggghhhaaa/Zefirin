using System.Diagnostics;

namespace Zefirin.ImageWorker;

/// <summary>Runs another program, which is FFmpeg, in the sandbox. Its input and result are files in one folder.</summary>
internal static class ProgramRunner
{
    /// <returns>What the program returned.</returns>
    public static int Run(string folder, int megabytes, string program, string[] arguments)
    {
        // The server sends a line once the limits for this process are set.
        using (var input = Console.OpenStandardInput())
            if (input.ReadByte() < 0) return 1;

        if (OperatingSystem.IsLinux()) LinuxSandbox.Become(folder, (ulong)megabytes * 1024 * 1024, program, arguments);
        Sandbox.Enter(folder);
        // On Windows it gets the same low rights and the same limits as this one.
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { WorkingDirectory = folder })!;
        process.WaitForExit();
        return process.ExitCode;
    }
}
