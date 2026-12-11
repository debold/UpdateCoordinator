using System.IO.Compression;

using Microsoft.Extensions.Time.Testing;

using SUSyphos.Agent.Actions;
using SUSyphos.Common.Diagnostics;
using SUSyphos.Contracts.Agents;

namespace SUSyphos.Agent.Tests;

public sealed class LogCollectorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SUSyphos.Tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 19, 12, 0, 0, TimeSpan.Zero));

    public LogCollectorTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void WinGetLogs_ArePackedBelowTheirFolder_AfterTheAgentLogs()
    {
        var winget = Path.Combine(_directory, "WinGet");
        var com = Path.Combine(_directory, "defaultState");
        Directory.CreateDirectory(winget);
        Directory.CreateDirectory(com);
        Write("agent-20261019.log", "agent", _time.GetUtcNow().AddHours(-1));
        File.WriteAllText(Path.Combine(winget, "helper-20261019.log"), "steps");
        File.SetLastWriteTimeUtc(Path.Combine(winget, "helper-20261019.log"), _time.GetUtcNow().UtcDateTime);
        File.WriteAllText(Path.Combine(com, "WinGetCOM-2026-10-19-11-00-00.000.log"), "engine");
        File.SetLastWriteTimeUtc(Path.Combine(com, "WinGetCOM-2026-10-19-11-00-00.000.log"), _time.GetUtcNow().UtcDateTime);
        File.WriteAllText(Path.Combine(com, "installer.exe"), "not a log");

        var (archive, files) = new LogCollector(_directory, _time, [new LogSource(winget, "*.log", "WinGet/"), new LogSource(com, "WinGetCOM-*.log", "WinGetCOM/"), new LogSource(Path.Combine(_directory, "missing"), "*.log", "x/")]).Collect();

        Assert.Equal(3, files);
        using var zip = new ZipArchive(new MemoryStream(archive));
        Assert.Equal([DiagnosticArchive.CollectionFile, "agent-20261019.log", "WinGet/helper-20261019.log", "WinGetCOM/WinGetCOM-2026-10-19-11-00-00.000.log"], zip.Entries.Select(e => e.FullName));
        var collection = Text(zip, DiagnosticArchive.CollectionFile);
        Assert.Contains("Included (3):", collection, StringComparison.Ordinal);
        Assert.Contains("Missing folder: " + Path.Combine(_directory, "missing"), collection, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyRecentAgentLogs_ArePacked()
    {
        Write("agent-20261019.log", "today", _time.GetUtcNow().AddHours(-1));
        Write("agent-20261018.log", "yesterday", _time.GetUtcNow().AddDays(-1));
        Write("agent-20261001.log", "old", _time.GetUtcNow().AddDays(-18));
        Write("secrets.txt", "not a log", _time.GetUtcNow());
        Write("other-20261019.log", "other component", _time.GetUtcNow());

        var (archive, files) = new LogCollector(_directory, _time).Collect();

        Assert.Equal(2, files);
        Assert.Equal([DiagnosticArchive.CollectionFile, "agent-20261019.log", "agent-20261018.log"], Entries(archive));
    }

    [Fact]
    public void LogStillBeingWritten_CanBeRead()
    {
        var path = Write("agent-20261019.log", "line", _time.GetUtcNow());
        using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        Assert.Equal(1, new LogCollector(_directory, _time).Collect().Files);
    }

    [Fact]
    public void OlderFiles_AreLeftOutToStayBelowTheLimit()
    {
        var random = new Random(1);
        foreach (var (name, age) in new[] { ("agent-a.log", 1), ("agent-b.log", 2) })
        {
            var bytes = new byte[AgentActionList.MaxLogBytes * 3 / 4];
            random.NextBytes(bytes);
            var path = Path.Combine(_directory, name);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddHours(-age));
        }

        var (archive, files) = new LogCollector(_directory, _time).Collect();

        Assert.Equal(1, files);
        Assert.True(archive.Length <= AgentActionList.MaxLogBytes);
        Assert.Equal([DiagnosticArchive.CollectionFile, "agent-a.log"], Entries(archive));
        using var zip = new ZipArchive(new MemoryStream(archive));
        Assert.Contains("Left out to stay below the size limit (1):", Text(zip, DiagnosticArchive.CollectionFile), StringComparison.Ordinal);
    }

    [Fact]
    public void ManyLargeLogs_ArePackedWithoutBuildingSeveralArchives()
    {
        var random = new Random(2);
        for (var age = 1; age <= 5; age++)
        {
            var bytes = new byte[AgentActionList.MaxLogBytes / 2];
            random.NextBytes(bytes);
            var path = Path.Combine(_directory, $"agent-{age}.log");
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddHours(-age));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var (archive, files) = new LogCollector(_directory, _time).Collect();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, files);
        Assert.True(archive.Length <= AgentActionList.MaxLogBytes);

        // One archive (with stream growth and the final copy) at most; repacking would allocate several times the limit.
        Assert.True(allocated < 5L * AgentActionList.MaxLogBytes, $"Allocated {allocated / (1024 * 1024)} MB.");
    }

    [Fact]
    public void MissingFolder_GivesEmptyArchive()
    {
        var (archive, files) = new LogCollector(Path.Combine(_directory, "missing"), _time).Collect();

        Assert.Equal(0, files);
        Assert.Equal([DiagnosticArchive.CollectionFile], Entries(archive));
    }

    [Fact]
    public void ProducedTexts_AreIncluded_AndAFailingOneIsNoted()
    {
        Write("agent-20261019.log", "agent", _time.GetUtcNow());

        var (archive, files) = new LogCollector(_directory, _time, [new ArchiveText("Events/Application.txt", () => "MsiInstaller 1033"), new ArchiveText("Events/Broken.txt", () => throw new InvalidOperationException("no access"))]).Collect();

        Assert.Equal(2, files);
        using var zip = new ZipArchive(new MemoryStream(archive));
        Assert.Equal("MsiInstaller 1033", Text(zip, "Events/Application.txt"));
        Assert.Null(zip.GetEntry("Events/Broken.txt"));
        Assert.Contains("Not produced: Events/Broken.txt (InvalidOperationException: no access)", Text(zip, DiagnosticArchive.CollectionFile), StringComparison.Ordinal);
    }

    [Fact]
    public void ServerParts_CoverEventsWinGetScriptsTempFoldersAndAgentUpdates()
    {
        var parts = LogCollector.ServerParts(_directory, _time);

        Assert.IsType<ArchiveText>(parts[0]);
        var prefixes = parts.OfType<LogSource>().Select(s => s.Prefix).Distinct().ToList();
        Assert.Equal(["WinGet/", "Scripts/", "WinGetCOM/", "AgentUpdate/", "SystemTemp/", "WindowsTemp/", "OneDrive/"], prefixes);
        Assert.Contains(parts.OfType<LogSource>(), s => s.Prefix == "OneDrive/" && s.Directory.EndsWith(@"systemprofile\AppData\Local\Microsoft\OneDrive\setup\logs", StringComparison.OrdinalIgnoreCase) && s.Pattern == "Update_*.log");
        Assert.Contains(parts.OfType<LogSource>(), s => s.Prefix == "OneDrive/" && s.Pattern == "Install_*.log");
        Assert.All(parts.OfType<LogSource>(), s => Assert.EndsWith(".log", s.Pattern, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TempFolders_GiveOnlyTopLevelLogs()
    {
        var temp = Path.Combine(_directory, "SystemTemp");
        Directory.CreateDirectory(Path.Combine(temp, "sub"));
        File.WriteAllText(Path.Combine(temp, "dd_vcredist_x86_20261019.log"), "burn");
        File.WriteAllText(Path.Combine(temp, "MSI1a2b.LOG"), "msi");
        File.WriteAllText(Path.Combine(temp, "setup.exe"), "binary");
        File.WriteAllText(Path.Combine(temp, "sub", "nested.log"), "nested");
        foreach (var file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, _time.GetUtcNow().UtcDateTime);
        }

        var (archive, _) = new LogCollector(Path.Combine(_directory, "missing"), _time, [new LogSource(temp, "*.log", "SystemTemp/")]).Collect();

        using var zip = new ZipArchive(new MemoryStream(archive));
        Assert.Equal(["SystemTemp/MSI1a2b.LOG", "SystemTemp/dd_vcredist_x86_20261019.log", DiagnosticArchive.CollectionFile], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
    }

    private static string Text(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private string Write(string name, string content, DateTimeOffset modified)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
        return path;
    }

    private static List<string> Entries(byte[] archive)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        return [.. zip.Entries.Select(e => e.Name)];
    }
}
