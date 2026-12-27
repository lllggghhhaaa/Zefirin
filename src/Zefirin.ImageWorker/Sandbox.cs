using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Zefirin.ImageWorker;

/// <summary>Gives up rights this process doesn't need once everything is loaded.</summary>
internal static partial class Sandbox
{
    private const uint TokenQueryAndAdjustDefault = 0x0008 | 0x0080;
    private const int TokenIntegrityLevel = 25;
    private const uint LabelInformation = 0x10;
    private const int LowLabelSid = 66;
    private const uint IntegrityAttribute = 0x20;

    /// <summary>On Windows, lowers the integrity level: from then on the process can't change files or other processes of the user.</summary>
    /// <param name="scratch">The only folder it can write to.</param>
    public static unsafe void Enter(string scratch)
    {
        if (OperatingSystem.IsLinux()) LinuxSandbox.Enter();
        if (!OperatingSystem.IsWindows()) return;

        // A label of low integrity, also for what will be created inside.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;OICI;NW;;;LW)", 1, out var descriptor, 0)) throw new Win32Exception();
        var labelled = SetFileSecurityW(scratch, LabelInformation, descriptor);
        var error = Marshal.GetLastPInvokeError();
        LocalFree(descriptor);
        if (!labelled) throw new Win32Exception(error);

        var size = 68u; // SECURITY_MAX_SID_SIZE
        var sid = stackalloc byte[(int)size];
        if (!CreateWellKnownSid(LowLabelSid, 0, sid, ref size)) throw new Win32Exception();
        if (!OpenProcessToken(-1, TokenQueryAndAdjustDefault, out var token)) throw new Win32Exception();
        try
        {
            var label = new MandatoryLabel { Sid = sid, Attributes = IntegrityAttribute };
            if (!SetTokenInformation(token, TokenIntegrityLevel, &label, (uint)sizeof(MandatoryLabel) + size)) throw new Win32Exception();
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MandatoryLabel
    {
        public byte* Sid;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateWellKnownSid(int type, nint domain, byte* sid, ref uint size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetTokenInformation(nint token, int kind, void* value, uint length);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, nint size);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileSecurityW(string path, uint information, nint descriptor);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
