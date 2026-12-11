using System;
using Ghostty.Core.Ssh;
using Xunit;

namespace Ghostty.Tests.Ssh;

public class ImagePasteTests
{
    [Fact]
    public void FileName_IsTimestamped()
    {
        var at = new DateTime(2026, 12, 11, 16, 15, 0);
        Assert.Equal("screenshot-20261211-161500.png", ImagePaste.FileName(at));
        Assert.Equal("screenshot-20261211-161500-2.png", ImagePaste.FileName(at, 2));
    }

    [Fact]
    public void BatchScript_PrintsHomeCreatesFolderAndKeepsFilePrivate()
    {
        var script = ImagePaste.BatchScript("a.png", "screenshot-1.png");
        Assert.Equal(
            "pwd\n" +
            "-mkdir .cache\n" +
            "-mkdir .cache/wintty\n" +
            "-mkdir .cache/wintty/pastes\n" +
            "-chmod 700 .cache/wintty/pastes\n" +
            "put a.png .cache/wintty/pastes/screenshot-1.png\n" +
            "chmod 600 .cache/wintty/pastes/screenshot-1.png\n",
            script);
    }

    [Theory]
    [InlineData("a b.png")]
    [InlineData("a;rm.png")]
    [InlineData("../x.png")]
    [InlineData("-x.png")]
    [InlineData("C:\\tmp\\x.png")]
    [InlineData("")]
    public void BatchScript_RejectsNamesThatNeedQuoting(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => ImagePaste.BatchScript(name, "ok.png"));
        Assert.ThrowsAny<ArgumentException>(() => ImagePaste.BatchScript("ok.png", name));
    }

    [Fact]
    public void SftpArgs_CarryPortOptionsAndDestination()
    {
        var t = SshCommandLine.Parse("ssh -p 2222 -i C:\\k\\id -J bastion jgill@devel.local")!;
        Assert.Equal(
            new[] { "-b", "C:\\t\\batch.txt", "-P", "2222", "-i", "C:\\k\\id", "-J", "bastion", "--", "jgill@devel.local" },
            ImagePaste.SftpArgs(t, "C:\\t\\batch.txt"));
    }

    [Fact]
    public void SftpArgs_BracketsLiteralIpv6()
    {
        var t = new SshTarget("fe80::1", "me");
        var args = ImagePaste.SftpArgs(t, "b.txt");
        Assert.Equal("me@[fe80::1]", args[^1]);
    }

    [Fact]
    public void ParseHome_ReadsPwdLine()
    {
        var stdout = "sftp> pwd\r\nRemote working directory: /home/jgill\r\nsftp> -mkdir .cache\r\n";
        Assert.Equal("/home/jgill", ImagePaste.ParseHome(stdout));
        Assert.Null(ImagePaste.ParseHome("sftp> pwd\n"));
        Assert.Null(ImagePaste.ParseHome(null));
        // A Windows OpenSSH server answers with a drive path; not a path to type.
        Assert.Null(ImagePaste.ParseHome("Remote working directory: C:/Users/x"));
    }

    [Fact]
    public void TypedPath_IsAbsoluteWithTrailingSpace()
    {
        Assert.Equal(
            "/home/jgill/.cache/wintty/pastes/screenshot-1.png ",
            ImagePaste.TypedPath("/home/jgill", "screenshot-1.png"));
        Assert.Equal(
            "/root/.cache/wintty/pastes/s.png ",
            ImagePaste.TypedPath("/root/", "s.png"));
    }

    [Fact]
    public void TypedPath_QuotesAHomeAShellWouldSplit()
    {
        Assert.Equal(
            "'/home/my user/.cache/wintty/pastes/s.png' ",
            ImagePaste.TypedPath("/home/my user", "s.png"));
        Assert.Equal(
            "'/home/o'\\''neil/.cache/wintty/pastes/s.png' ",
            ImagePaste.TypedPath("/home/o'neil", "s.png"));
    }
}
