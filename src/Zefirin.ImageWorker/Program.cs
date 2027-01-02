using Zefirin.Imaging;
using Zefirin.ImageWorker;

// Started by the server, which sends jobs through standard input and reads the results from standard output.
// Decoders of image formats have had many security holes, so they run here, away from the keys and files.
if (args is ["run", var folder, var megabytes, var program, .. var arguments]) return ProgramRunner.Run(folder, int.Parse(megabytes), program, arguments);
if (OperatingSystem.IsLinux()) LinuxSandbox.Restart(args[0], args.Length > 1 ? args[1] : null);
await using var input = Console.OpenStandardInput();
await using var output = Console.OpenStandardOutput();
Console.SetOut(TextWriter.Null); // Nothing else may end up between the messages.

// The folder is this process's own; the image library reads its settings from there.
// Some encoders need temporary files, for which there is one folder it can still write to afterwards.
var scratch = Directory.CreateDirectory(Path.Combine(args[0], "tmp")).FullName;
var forJpegs = args.Length > 1; // Then it does nothing else, and doesn't need the memory for it.
if (forJpegs) Jxl.Load(args[1]);
else Processor.Initialize(args[0], scratch);
Sandbox.Enter(scratch);
while (await Protocol.ReadAsync(input, ImagingJson.Default.ImageJob, int.MaxValue) is var (job, data))
{
    var (result, image) = job.Format == ImageJob.SandboxTest ? (SandboxTest.Run(job.Position), []) : forJpegs ? RunJpeg(job, data) : Processor.Run(job, data);
    await Protocol.WriteAsync(output, result, ImagingJson.Default.ImageJobResult, image);
}

return 0;

static (ImageJobResult, byte[]) RunJpeg(ImageJob job, byte[] data)
{
    var made = job.Format switch
    {
        ImageJob.JpegPack => Jxl.Pack(data),
        ImageJob.JpegUnpack => Jxl.Unpack(data, job.Width ?? 0),
        _ => [],
    };
    return (new ImageJobResult(made is null ? "This JPEG is not supported." : null, "", 0, 0, 0, 0), made ?? []);
}
