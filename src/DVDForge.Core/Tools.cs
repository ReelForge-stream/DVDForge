using System.Diagnostics;
using System.Text;

namespace DVDForge.Core;

/// <summary>Where ffmpeg, ffprobe, dvdauthor and spumux are: the app's own tools folder first, then PATH.</summary>
public sealed class Tools
{
    public required string Ffmpeg { get; init; }
    public required string Ffprobe { get; init; }
    public required string DvdAuthor { get; init; }
    public required string Spumux { get; init; }

    static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";

    /// <summary>
    /// Finds the tools in <paramref name="folder"/> (default: DVDFORGE_TOOLS, then "tools" beside the app),
    /// falling back to PATH for any that aren't there.
    /// </summary>
    public static Tools Find(string? folder = null)
    {
        folder ??= Environment.GetEnvironmentVariable("DVDFORGE_TOOLS") ?? Path.Combine(AppContext.BaseDirectory, "tools");
        string Pick(string name)
        {
            string local = Path.Combine(folder, name + Exe);
            if (File.Exists(local)) return local;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (dir.Length == 0) continue;
                string p = Path.Combine(dir, name + Exe);
                if (File.Exists(p)) return p;
            }
            return name + Exe; // let it fail with a clear message when run
        }
        return new Tools { Ffmpeg = Pick("ffmpeg"), Ffprobe = Pick("ffprobe"), DvdAuthor = Pick("dvdauthor"), Spumux = Pick("spumux") };
    }

    /// <summary>Which tools can't be found, by name, for a message at start-up.</summary>
    public IReadOnlyList<string> Missing() =>
        new[] { Ffmpeg, Ffprobe, DvdAuthor, Spumux }.Where(p => !File.Exists(p)).Select(Path.GetFileName).ToList()!;
}

/// <summary>A finished tool run: its exit code and what it printed.</summary>
public sealed record RunResult(int ExitCode, string Output, string Error);

/// <summary>Runs the command-line tools: no window, cancellable, with each line handed over as it comes.</summary>
public static class Runner
{
    public static async Task<RunResult> RunAsync(
        string exe,
        IEnumerable<string> args,
        CancellationToken ct,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        string? stdinFile = null,
        string? stdoutFile = null,
        string? workDir = null,
        IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = stdoutFile is null,
            RedirectStandardInput = stdinFile is not null,
            WorkingDirectory = workDir ?? Environment.CurrentDirectory,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (stdoutFile is null) psi.StandardOutputEncoding = Encoding.UTF8;
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        // spumux reads the menu from stdin and writes to stdout: plain files, so run it through the shell-free path
        // by streaming ourselves.
        if (stdoutFile is not null) psi.RedirectStandardOutput = true;

        using var p = new Process { StartInfo = psi };
        try
        {
            p.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"Couldn't start {Path.GetFileName(exe)}: {e.Message}", e);
        }

        var err = new StringBuilder();
        var outText = new StringBuilder();
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });

        var errTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await p.StandardError.ReadLineAsync()) is not null)
            {
                lock (err) err.AppendLine(line);
                onErrorLine?.Invoke(line);
            }
        });

        Task outTask;
        if (stdoutFile is not null)
        {
            outTask = Task.Run(async () =>
            {
                await using var fs = File.Create(stdoutFile);
                await p.StandardOutput.BaseStream.CopyToAsync(fs);
            });
        }
        else
        {
            outTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await p.StandardOutput.ReadLineAsync()) is not null)
                {
                    outText.AppendLine(line);
                    onOutputLine?.Invoke(line);
                }
            });
        }

        if (stdinFile is not null)
        {
            await using (var src = File.OpenRead(stdinFile))
            {
                try { await src.CopyToAsync(p.StandardInput.BaseStream, ct); }
                catch (IOException) { /* the tool stopped reading: its error says why */ }
            }
            try { p.StandardInput.Close(); } catch (IOException) { }
        }

        await Task.WhenAll(errTask, outTask);
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return new RunResult(p.ExitCode, outText.ToString(), err.ToString());
    }

    /// <summary>The last few lines a tool printed, for an error message.</summary>
    public static string Tail(string text, int lines = 6) =>
        string.Join(Environment.NewLine, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(lines).Select(l => l.TrimEnd()));
}
