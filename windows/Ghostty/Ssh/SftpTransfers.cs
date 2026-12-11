using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ghostty.Core.Notifications;
using Ghostty.Core.Ssh;

namespace Ghostty.Ssh;

/// <summary>
/// Runs file transfers to and from a pane's ssh host with the system
/// <c>scp.exe</c>, so they authenticate exactly as the user's own ssh
/// does: same keys, agent, <c>~/.ssh/config</c> and <c>known_hosts</c>.
///
/// <para>
/// A transfer first runs hidden with prompts forbidden (<c>scp -B</c>),
/// reporting through an in-window notice. When that fails because the
/// host wants something only the user can give -- a password, a key
/// passphrase, a yes to a new host key -- the same transfer is handed to
/// <paramref name="runVisible"/>, which runs it in a terminal tab where
/// they can answer.
/// </para>
/// </summary>
internal static class SftpTransfers
{
    /// <summary>
    /// Windows' own OpenSSH client, by full path so a different scp earlier
    /// on PATH (Git's, Cygwin's) is not picked up by accident; falls back
    /// to PATH when OpenSSH is installed somewhere else.
    /// </summary>
    internal static string ScpPath
    {
        get
        {
            var system = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "scp.exe");
            return File.Exists(system) ? system : "scp.exe";
        }
    }

    /// <summary>Windows' OpenSSH <c>sftp.exe</c>, found the same way as <see cref="ScpPath"/>.</summary>
    internal static string SftpPath
    {
        get
        {
            var system = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "sftp.exe");
            return File.Exists(system) ? system : "sftp.exe";
        }
    }

    // The last name handed out, so a second paste in the same second gets
    // a suffix instead of replacing the first. UI thread only.
    private static string? _lastPasteStamp;
    private static int _pasteSequence;

    /// <summary>
    /// Upload a clipboard image to the host's paste folder, then call
    /// <paramref name="typeText"/> with its remote path. Nothing is typed
    /// unless the upload succeeded.
    /// </summary>
    public static async Task PasteImageAsync(SshTarget target, byte[] png, Action<string> typeText)
    {
        var notices = App.NotificationService;
        var now = DateTime.Now;
        var stamp = ImagePaste.FileName(now);
        _pasteSequence = stamp == _lastPasteStamp ? _pasteSequence + 1 : 0;
        _lastPasteStamp = stamp;
        var name = ImagePaste.FileName(now, _pasteSequence);

        var work = Path.Combine(Path.GetTempPath(), "Wintty", "paste-" + Guid.NewGuid().ToString("N"));
        using var cts = new CancellationTokenSource();
        var progress = new Notice
        {
            Title = $"Pasting image to {target.Display}",
            IsClosable = false,
            Actions = [new NoticeAction("Cancel", cts.Cancel)],
        };
        notices?.Show(progress);

        ProcessResult result;
        try
        {
            Directory.CreateDirectory(work);
            await File.WriteAllBytesAsync(Path.Combine(work, name), png, cts.Token);
            var script = Path.Combine(work, "batch.txt");
            await File.WriteAllTextAsync(script, ImagePaste.BatchScript(name, name), cts.Token);
            result = await RunProcessAsync(SftpPath, ImagePaste.SftpArgs(target, script), work, cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new ProcessResult(-1, "", "", Canceled: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            result = new ProcessResult(-1, ex.Message, "", Canceled: false);
        }
        finally
        {
            notices?.Dismiss(progress);
            try { Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        if (result.Canceled) return;

        if (result.ExitCode == 0)
        {
            var home = ImagePaste.ParseHome(result.Stdout);
            typeText(home is null
                ? "~/" + ImagePaste.RemoteDirectory + "/" + name + " "
                : ImagePaste.TypedPath(home, name));
            notices?.Show(new Notice
            {
                Title = $"Pasted image as {name}",
                Message = $"Saved in ~/{ImagePaste.RemoteDirectory} on {target.Display}.",
                Severity = NoticeSeverity.Success,
                AutoDismissAfter = TimeSpan.FromSeconds(5),
            });
            return;
        }

        // The folder lines may fail harmlessly (the folder exists); keep
        // their complaints out of what is classified and shown.
        var stderr = WithoutFolderNoise(result.Stderr);
        notices?.Show(new Notice
        {
            Title = "Could not paste the image",
            Message = ScpFailure.Classify(stderr) == ScpFailureKind.NeedsInteraction
                ? "The host asked for a password or passphrase. Image paste signs in only with an ssh key or agent; drop the image file on the pane instead."
                : ScpFailure.Summarize(stderr),
            Severity = NoticeSeverity.Error,
        });
    }

    private static string WithoutFolderNoise(string stderr)
    {
        var kept = new StringBuilder();
        foreach (var line in stderr.Split('\n'))
        {
            if (line.Contains("mkdir", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Couldn't create directory", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("setstat", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Append(line).Append('\n');
        }
        return kept.ToString();
    }

    public static Task UploadAsync(
        SshTarget target,
        IReadOnlyList<string> localPaths,
        string remoteDirectory,
        Action<string> runVisible)
    {
        var recursive = false;
        foreach (var path in localPaths)
            if (Directory.Exists(path)) { recursive = true; break; }

        var what = localPaths.Count == 1
            ? Path.GetFileName(localPaths[0].TrimEnd('\\', '/'))
            : $"{localPaths.Count} items";
        var where = $"{target.Display}:{remoteDirectory}";
        return RunAsync(
            running: $"Uploading {what} to {where}",
            done: $"Uploaded {what} to {where}",
            failed: $"Could not upload {what}",
            batchArgs: ScpCommand.Upload(target, localPaths, remoteDirectory, recursive, batch: true),
            visibleArgs: ScpCommand.Upload(target, localPaths, remoteDirectory, recursive, batch: false),
            runVisible: runVisible,
            doneActions: Array.Empty<NoticeAction>());
    }

    public static Task DownloadAsync(
        SshTarget target,
        string remotePath,
        string localDirectory,
        Action<string> runVisible)
    {
        var name = RemotePath.FileName(remotePath);
        var from = $"{target.Display}:{remotePath}";
        return RunAsync(
            running: $"Downloading {from}",
            done: $"Downloaded {name} to {localDirectory}",
            failed: $"Could not download {name}",
            batchArgs: ScpCommand.Download(target, remotePath, localDirectory, batch: true),
            visibleArgs: ScpCommand.Download(target, remotePath, localDirectory, batch: false),
            runVisible: runVisible,
            doneActions:
            [
                new NoticeAction("Show in folder", () => ShowInFolder(localDirectory, name)),
            ]);
    }

    private static async Task RunAsync(
        string running,
        string done,
        string failed,
        IReadOnlyList<string> batchArgs,
        IReadOnlyList<string> visibleArgs,
        Action<string> runVisible,
        IReadOnlyList<NoticeAction> doneActions)
    {
        var notices = App.NotificationService;
        using var cts = new CancellationTokenSource();

        var progress = new Notice
        {
            Title = running,
            IsClosable = false,
            Actions = [new NoticeAction("Cancel", cts.Cancel)],
        };
        notices?.Show(progress);

        ProcessResult result;
        try
        {
            result = await RunProcessAsync(ScpPath, batchArgs, workingDirectory: null, cts.Token);
        }
        catch (Exception ex)
        {
            result = new ProcessResult(-1, ex.Message, "", Canceled: false);
        }
        finally
        {
            notices?.Dismiss(progress);
        }

        if (result.Canceled)
        {
            notices?.Show(new Notice
            {
                Title = "Transfer canceled",
                Message = "Files already copied were left in place.",
                AutoDismissAfter = TimeSpan.FromSeconds(6),
            });
            return;
        }

        if (result.ExitCode == 0)
        {
            notices?.Show(new Notice
            {
                Title = done,
                Severity = NoticeSeverity.Success,
                Actions = doneActions,
                AutoDismissAfter = TimeSpan.FromSeconds(8),
            });
            return;
        }

        if (ScpFailure.Classify(result.Stderr) == ScpFailureKind.NeedsInteraction)
        {
            notices?.Show(new Notice
            {
                Title = "The host asked for sign-in",
                Message = "The transfer continues in a new tab, where you can answer it.",
                AutoDismissAfter = TimeSpan.FromSeconds(8),
            });
            runVisible(ScpCommand.ToCommandLine(ScpPath, visibleArgs));
            return;
        }

        notices?.Show(new Notice
        {
            Title = failed,
            Message = ScpFailure.Summarize(result.Stderr),
            Severity = NoticeSeverity.Error,
        });
    }

    private readonly record struct ProcessResult(int ExitCode, string Stderr, string Stdout, bool Canceled);

    private static async Task<ProcessResult> RunProcessAsync(
        string program, IReadOnlyList<string> args, string? workingDirectory, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = program,
            WorkingDirectory = workingDirectory ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            // An empty stdin: with -B nothing should be read, and a prompt
            // that slips through gets EOF instead of hanging the transfer.
            RedirectStandardInput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            // Bounded: a recursive copy can complain once per file.
            if (e.Data is not null && stderr.Length < 16 * 1024)
                lock (stderr) stderr.AppendLine(e.Data);
        };
        var stdout = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && stdout.Length < 16 * 1024)
                lock (stdout) stdout.AppendLine(e.Data);
        };

        process.Start();
        process.StandardInput.Close();
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // scp runs ssh as a child; take the whole tree down.
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new ProcessResult(-1, "", "", Canceled: true);
        }

        // WaitForExitAsync returns after the redirected streams reach EOF,
        // so both buffers are complete here.
        string err, output;
        lock (stderr) err = stderr.ToString();
        lock (stdout) output = stdout.ToString();
        return new ProcessResult(process.ExitCode, err, output, Canceled: false);
    }

    private static void ShowInFolder(string directory, string name)
    {
        try
        {
            var path = Path.Combine(directory, name);
            var psi = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
            if (File.Exists(path) || Directory.Exists(path))
                psi.ArgumentList.Add("/select," + path);
            else
                psi.ArgumentList.Add(directory);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            // Opening Explorer is a convenience; the file is already there.
        }
    }
}
