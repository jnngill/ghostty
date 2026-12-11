using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Ghostty.Core.Ssh;

/// <summary>
/// Pasting a clipboard image into an ssh pane: the image is uploaded to a
/// fixed folder on the host and its remote path is typed at the cursor,
/// so a program running there (an AI coding tool, an image viewer, a shell
/// command) can open it. Pure, so the file name, the sftp script and the
/// typed path are pinned by unit tests.
///
/// <para>
/// The upload is one <c>sftp -b</c> run rather than <c>scp</c>, because
/// the folder may not exist yet and scp cannot create parents. The script
/// prints the login folder first, which turns the relative upload path
/// into the absolute one that is typed: a <c>~</c> path is not expanded by
/// every program that reads it.
/// </para>
/// </summary>
public static class ImagePaste
{
    /// <summary>Where pasted images go, relative to the login folder.</summary>
    public const string RemoteDirectory = ".cache/wintty/pastes";

    /// <summary>
    /// <c>screenshot-YYYYMMDD-HHMMSS.png</c>, with a <c>-N</c> suffix for a
    /// second paste in the same second. Only letters, digits, '-' and '.':
    /// the name goes into an sftp script and is typed into a shell, and
    /// neither needs quoting for it.
    /// </summary>
    public static string FileName(DateTime localTime, int sequence = 0)
    {
        var stamp = localTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return sequence > 0
            ? $"screenshot-{stamp}-{sequence.ToString(CultureInfo.InvariantCulture)}.png"
            : $"screenshot-{stamp}.png";
    }

    /// <summary>
    /// The sftp batch script. <paramref name="localName"/> is a bare file
    /// name: sftp runs with its working folder set to the one holding the
    /// image, which keeps Windows path syntax out of the script (sftp reads
    /// '\' as an escape). Lines starting with '-' may fail without stopping
    /// the run: the folders usually exist already.
    /// </summary>
    public static string BatchScript(string localName, string remoteName)
    {
        RequireSimpleName(localName, nameof(localName));
        RequireSimpleName(remoteName, nameof(remoteName));
        var remote = RemoteDirectory + "/" + remoteName;
        var sb = new StringBuilder();
        sb.Append("pwd\n");
        sb.Append("-mkdir .cache\n");
        sb.Append("-mkdir .cache/wintty\n");
        sb.Append("-mkdir ").Append(RemoteDirectory).Append('\n');
        // Screenshots can hold anything on screen: keep them to the user.
        sb.Append("-chmod 700 ").Append(RemoteDirectory).Append('\n');
        sb.Append("put ").Append(localName).Append(' ').Append(remote).Append('\n');
        sb.Append("chmod 600 ").Append(remote).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// The <c>sftp</c> arguments: the batch file, the target's port and
    /// connection options, and the destination. <c>-b</c> also turns on
    /// BatchMode, so a host that wants a password fails instead of
    /// waiting for an answer nobody can give.
    /// </summary>
    public static IReadOnlyList<string> SftpArgs(SshTarget target, string batchFile)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrEmpty(batchFile);
        var args = new List<string> { "-b", batchFile };
        if (target.Port is { } port)
        {
            args.Add("-P");
            args.Add(port.ToString(CultureInfo.InvariantCulture));
        }
        args.AddRange(target.PassThrough);
        args.Add("--");
        // RemotePrefix is scp's "[user@]host:"; sftp takes the same
        // destination without the path separator.
        args.Add(target.RemotePrefix[..^1]);
        return args;
    }

    /// <summary>
    /// The login folder from sftp's <c>pwd</c> output
    /// ("Remote working directory: /home/user"), or null.
    /// </summary>
    public static string? ParseHome(string? stdout)
    {
        if (string.IsNullOrEmpty(stdout)) return null;
        const string marker = "Remote working directory: ";
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var at = line.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) continue;
            var home = line[(at + marker.Length)..].Trim();
            return home.Length > 0 && home[0] == '/' ? home : null;
        }
        return null;
    }

    /// <summary>
    /// What is typed at the cursor: the absolute remote path, then a space
    /// so the next word does not run into it. Single-quoted only when the
    /// login folder holds a character a shell would read as syntax.
    /// </summary>
    public static string TypedPath(string home, string remoteName)
    {
        ArgumentException.ThrowIfNullOrEmpty(home);
        RequireSimpleName(remoteName, nameof(remoteName));
        var path = home.TrimEnd('/') + "/" + RemoteDirectory + "/" + remoteName;
        foreach (var c in path)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_'))
                return "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "' ";
        }
        return path + " ";
    }

    private static void RequireSimpleName(string name, string param)
    {
        ArgumentException.ThrowIfNullOrEmpty(name, param);
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                throw new ArgumentException("file name must be letters, digits, '.', '-' or '_'", param);
        }
        if (name[0] is '.' or '-')
            throw new ArgumentException("file name must not start with '.' or '-'", param);
    }
}
