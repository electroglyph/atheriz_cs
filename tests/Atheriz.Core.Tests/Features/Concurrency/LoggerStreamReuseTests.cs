using System.Reflection;
using Atheriz.Core;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Tests.Features.Concurrency;

// Logger keeps one flushed append stream per resolved server.log path instead
// of probing and reopening the file for every record. Rotation (5 MB, five
// files), line serialization, directory-deletion recovery, failure recording,
// and console echo are preserved.
[Collection("Ported")]
public class LoggerStreamReuseTests
{
    private static string? ReadLogFileField()
    {
        var f = typeof(AtherizLogger).GetField("_logFile", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(f);
        return (string?)f!.GetValue(null);
    }

    private static object? ReadStreamField()
    {
        var f = typeof(AtherizLogger).GetField("_logStream", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(f);
        return f!.GetValue(null);
    }

    private static string? ReadActivePathField()
    {
        var f = typeof(AtherizLogger).GetField("_activeLogFile", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(f);
        return (string?)f!.GetValue(null);
    }

    [Fact]
    public void ResolvesAbsoluteLogPath_WhenSettingsInstalled()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_logstream_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dir, LogLevel = "info" });
            var file = ReadLogFileField();
            Assert.NotNull(file);
            Assert.True(Path.IsPathRooted(file));
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), "server.log"), file);
        }
        finally
        {
            AtherizLogger.ApplySettings();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RelativePathOutsideGameFolder_DisablesFileTarget()
    {
        using var env = GlobalTestEnv.Enter();
        Assert.False(Atheriz.Core.Utils.GameUtils.IsInGameFolder());
        var rel = "atheriz_nolog_" + Guid.NewGuid().ToString("N");
        try
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = rel, LogLevel = "info" });
            Assert.Null(ReadLogFileField());
            AtherizLogger.LogInformation("disabled-target probe");
            Assert.False(Directory.Exists(Path.GetFullPath(rel)));
        }
        finally
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = env.TempPath });
            try { if (Directory.Exists(Path.GetFullPath(rel))) Directory.Delete(Path.GetFullPath(rel), recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReusesOpenStream_AcrossWrites()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_logreuse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var first = "reuse-first-" + Guid.NewGuid().ToString("N");
        var second = "reuse-second-" + Guid.NewGuid().ToString("N");
        try
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dir, LogLevel = "info" });
            AtherizLogger.LogInformation(first);
            var streamOne = ReadStreamField();
            Assert.NotNull(streamOne);
            AtherizLogger.LogInformation(second);
            var streamTwo = ReadStreamField();
            Assert.NotNull(streamTwo);
            Assert.Same(streamOne, streamTwo);
            var text = File.ReadAllText(Path.Combine(dir, "server.log"));
            Assert.Contains(first, text);
            Assert.Contains(second, text);
        }
        finally
        {
            AtherizLogger.ApplySettings();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsChange_ReopensNewFile()
    {
        using var env = GlobalTestEnv.Enter();
        var dirA = Path.Combine(Path.GetTempPath(), "atheriz_logmove_a_" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "atheriz_logmove_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var markerA = "move-a-" + Guid.NewGuid().ToString("N");
        var markerB = "move-b-" + Guid.NewGuid().ToString("N");
        try
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dirA, LogLevel = "info" });
            AtherizLogger.LogInformation(markerA);
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dirB, LogLevel = "info" });
            AtherizLogger.LogInformation(markerB);
            Assert.Equal(Path.Combine(Path.GetFullPath(dirB), "server.log"), ReadActivePathField());
            Assert.Contains(markerA, File.ReadAllText(Path.Combine(dirA, "server.log")));
            Assert.Contains(markerB, File.ReadAllText(Path.Combine(dirB, "server.log")));
            Assert.DoesNotContain(markerB, File.ReadAllText(Path.Combine(dirA, "server.log")));
        }
        finally
        {
            AtherizLogger.ApplySettings();
            try { Directory.Delete(dirA, recursive: true); } catch { }
            try { Directory.Delete(dirB, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Rotation_PreservesFiveFilePolicy()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_logrotate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dir, LogLevel = "info" });
            var file = Path.Combine(dir, "server.log");
            // Pre-fill just under the 5 MB cap so the next record rotates.
            var filler = new string('r', 1024);
            using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                long remaining = AtherizLogger.MaxFileBytes - 256;
                var bytes = System.Text.Encoding.UTF8.GetBytes(filler + "\n");
                while (remaining > 0)
                {
                    var take = (int)Math.Min(bytes.Length, remaining);
                    fs.Write(bytes, 0, take);
                    remaining -= take;
                }
            }
            var marker = "rotate-marker-" + Guid.NewGuid().ToString("N");
            AtherizLogger.LogInformation(marker + new string('x', 512));
            Assert.True(File.Exists(file + ".1"), "rotation must move the full log to server.log.1");
            Assert.Contains(marker, File.ReadAllText(file));
            Assert.False(File.Exists(file + ".6"), "rotation must keep at most five backups");
        }
        finally
        {
            AtherizLogger.ApplySettings();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ConcurrentWrites_SerializeLines()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_logconc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dir, LogLevel = "info" });
            int threads = 8, perThread = 25;
            var writers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
            {
                for (int k = 0; k < perThread; k++)
                    AtherizLogger.LogInformation($"conc-t{t}-k{k}-" + Guid.NewGuid().ToString("N"));
            })).ToList();
            writers.ForEach(t => t.Start());
            writers.ForEach(t => Assert.True(t.Join(15000)));
            var lines = File.ReadAllLines(Path.Combine(dir, "server.log"));
            Assert.Equal(threads * perThread, lines.Length);
            Assert.All(lines, l => Assert.Contains("conc-t", l));
        }
        finally
        {
            AtherizLogger.ApplySettings();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WriteFailure_RecordsAndRecovers()
    {
        using var env = GlobalTestEnv.Enter();
        string tag = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(Path.GetTempPath(), $"atheriz_logrecover_{tag}");
        Directory.CreateDirectory(dir);
        AtherizLogger.ApplySettings(new AtherizSettings { SavePath = dir, LogLevel = "info" });
        try
        {
            string before = $"recover-before-{tag}";
            AtherizLogger.LogInformation(before);
            string logFile = Path.Combine(dir, "server.log");
            Assert.True(File.Exists(logFile) && File.ReadAllText(logFile).Contains(before));
            Directory.Delete(dir, recursive: true);
            File.WriteAllText(dir, "blocking file");
            try
            {
                AtherizLogger.LogInformation($"recover-during-{tag}");
            }
            finally
            {
                File.Delete(dir);
                Directory.CreateDirectory(dir);
            }
            var ticksField = typeof(AtherizLogger).GetField("_lastFileFailureTicks", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(ticksField);
            Assert.NotEqual(0L, (long)ticksField!.GetValue(null)!);
            string after = $"recover-after-{tag}";
            AtherizLogger.LogInformation(after);
            Assert.Contains(after, File.ReadAllText(Path.Combine(dir, "server.log")));
        }
        finally
        {
            AtherizLogger.ApplySettings();
            try { if (File.Exists(dir)) File.Delete(dir); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
