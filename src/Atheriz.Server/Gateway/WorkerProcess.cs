using System.IO.Pipes;
using System.Reflection;
using System.Threading.Channels;
using Atheriz.Core.Plugins;
using Atheriz.Server.Cli;

namespace Atheriz.Server.Gateway;

internal sealed class WorkerProcess : IDisposable
{
    internal const string SourceKey = "ATHERIZ_GATEWAY_SOURCE";
    internal static string Entry => Environment.GetEnvironmentVariable(SourceKey) ??
        Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("Missing game host.");
    private readonly Channel<Frame> _control = Channel.CreateBounded<Frame>(1024);
    private readonly Process _process;
    private readonly string _directory;
    internal PipeLink Link { get; }
    internal string Address { get; set; } = "";
    internal int Id => _process.Id;

    // The source bin directory remains writable while this generation runs on Windows.
    internal static string Stage(string entry)
    {
        string source = Path.GetDirectoryName(Path.GetFullPath(entry)) ?? throw new IOException("Missing build directory.");
        var target = Directory.CreateTempSubdirectory("atheriz-").FullName;
        foreach (string file in Directory.EnumerateFiles(source, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }))
        {
            string path = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? target);
            File.Copy(file, path);
        }
        return Path.Combine(target, Path.GetFileName(entry));
    }

    internal WorkerProcess(Action<WorkerProcess, Frame> deliver, Action<WorkerProcess> exited, string? stagedEntry = null)
    {
        string entry = stagedEntry ?? Stage(Entry);
        _directory = Path.GetDirectoryName(entry) ?? throw new IOException("Missing staged build.");
        var receive = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var send = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        Link = new(receive, send);
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(entry);
        start.ArgumentList.Add("gateway-worker");
        start.ArgumentList.Add(send.GetClientHandleAsString());
        start.ArgumentList.Add(receive.GetClientHandleAsString());
        start.Environment.Remove(DaemonSpawner.DaemonEnvKey);
        if (EngineBuilder.TryResolveEngineRoot(out string? root)) start.Environment["ATHERIZ_ROOT"] = root;
        try
        {
            _process = Process.Start(start) ?? throw new IOException("Could not launch game worker.");
            send.DisposeLocalCopyOfClientHandle();
            receive.DisposeLocalCopyOfClientHandle();
        }
        catch
        {
            Link.Dispose();
            throw;
        }
        _ = PumpAsync(deliver, exited);
    }

    private async Task PumpAsync(Action<WorkerProcess, Frame> deliver, Action<WorkerProcess> exited)
    {
        var writer = Link.WriteAsync();
        try
        {
            while (!writer.IsCompleted)
            {
                var frame = await Link.ReceiveAsync();
                if (frame.Kind is Kind.Reserved or Kind.Hello or Kind.Ready or Kind.Snapshot or Kind.Prepared or Kind.Refused or Kind.Resumed)
                    await _control.Writer.WriteAsync(frame);
                else deliver(this, frame);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        catch (Exception ex) { Console.Error.WriteLine(ex); }
        finally
        {
            _control.Writer.TryComplete();
            exited(this);
        }
    }

    internal ValueTask<Frame> ReadAsync(CancellationToken token) => _control.Reader.ReadAsync(token);
    internal async Task VerifyAsync(AtherizSettings settings, CancellationToken token)
    {
        var frame = await ReadAsync(token);
        if (frame.Kind != Kind.Hello || frame.Read<string>() != GameWorker.Describe(settings))
            throw new InvalidOperationException("Incompatible game host, save path or listener configuration.");
    }

    internal async Task ExitAsync(Kind kind, CancellationToken token)
    {
        Link.Send(new(kind));
        await _process.WaitForExitAsync(token);
        if (_process.ExitCode != 0) throw new IOException($"Worker exited with status {_process.ExitCode}.");
    }

    public void Dispose()
    {
        Link.Dispose();
        if (!_process.HasExited && !_process.WaitForExit(3000))
        {
            _process.Kill();
            _process.WaitForExit();
        }
        _process.Dispose();
        try { Directory.Delete(_directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
    }
}
