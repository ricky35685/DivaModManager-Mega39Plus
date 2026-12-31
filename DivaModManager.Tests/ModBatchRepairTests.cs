using System.Text.Json;
using DivaModManager.Batch;
using DivaModManager.SongPacks;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.IO;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModBatchRepairTests
{
    private const string Folder = "测试服装";
    private const string Config = "name = '衣服'\nversion = '1.2'\nauthor = '作者'\nenabled = true\ninclude = ['.']\n";
    private const string Anchor = "rom/objset/base.farc";
    private const string Missing = "rom/objset/item.farc";
    private const string Empty = "rom/objset/zero.farc";
    private const string Page = "https://gamebanana.com/mods/123";
    private const string Diva = "https://divamodarchive.com/post/123";

    private static string Metadata(string page = Page, int day = 1) => JsonSerializer.Serialize(new
    {
        homepage = page, submitter = "作者", cat = "Module",
        lastupdate = day == 0 ? (DateTime?)null : new DateTime(2026, 4, day, 0, 0, 0, DateTimeKind.Utc),
        skippedupdate = "2026-07-01T00:00:00Z", extra = 543
    });

    private static string Backup(PackWorkspace temp, string stamp = "20260404-102003-a918268fc7") =>
        Path.Combine(temp.Root, ".DivaModManager-Backups", "Mods", stamp, Folder);

    private static string Save(string root, string file, string text)
    {
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static void Archive(string root, string file, string name = "item.bin")
    {
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = new FarcArchive { IsCompressed = true };
        using var stream = new MemoryStream([1, 2, 3, 0, 8, 9, 7, 4]);
        archive.Add(name, stream, true, ConflictPolicy.Replace);
        archive.Save(path);
    }

    private static (string Local, string Source) Prepare(PackWorkspace temp, string page = Page,
        string config = Config, int day = 1)
    {
        var local = Path.Combine(temp.Mods, Folder);
        var saved = Backup(temp);
        foreach (var root in new[] { local, saved })
        {
            Save(root, "config.toml", config);
            Save(root, "mod.json", Metadata(page, day));
            Directory.CreateDirectory(Path.Combine(root, "rom", "objset"));
        }
        Archive(saved, Anchor);
        File.Copy(Path.Combine(saved, Anchor), Path.Combine(local, Anchor));
        Archive(saved, Missing);
        return (local, saved);
    }

    private static Task<BatchResult> Repair(PackWorkspace temp, IProgress<string>? progress = null,
        CancellationToken token = default) => ModBatchRepair.RunAsync(temp.Mods, Folder, progress, token);

    private static void Untouched(PackWorkspace temp, string local)
    {
        Assert.False(File.Exists(Path.Combine(local, Missing)));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, ".DivaModManager-Backups", "Repairs")));
    }

    [Theory]
    [InlineData(Page)]
    [InlineData(Diva)]
    [InlineData("https://gamebanana.com/skins/123")]
    public async Task RestoresOnlyGapsAndSupportsJournalUndo(string page)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp, page);
        Archive(saved, Empty);
        var empty = Save(local, Empty, "");
        var loader = $"enabled = true\nmods = 'Mods'\npriority = ['Other', '{Folder}']\n";
        var path = Save(temp.Root, "config.toml", loader);
        var original = RepairTarget.Fingerprint(local, default, allContents: true);
        var source = RepairTarget.Fingerprint(saved, default, allContents: true);

        var result = await Repair(temp);
        Assert.True(result.State == BatchState.Succeeded, result.Message);
        Assert.True(result.Changed);
        Assert.True(Directory.Exists(result.Backup));
        foreach (var asset in new[] { Missing, Empty })
            Assert.Equal(File.ReadAllBytes(Path.Combine(saved, asset)), File.ReadAllBytes(Path.Combine(local, asset)));
        Assert.Equal(Config, File.ReadAllText(Path.Combine(local, "config.toml")));
        Assert.Equal(Metadata(page), File.ReadAllText(Path.Combine(local, "mod.json")));
        Assert.Equal(loader, File.ReadAllText(path));
        Assert.Equal(source, RepairTarget.Fingerprint(saved, default, allContents: true));
        Assert.Equal(BatchState.Skipped, (await Repair(temp)).State);

        var journal = RepairJournal.Latest(RepairTarget.Capture(temp.Mods, local, default));
        Assert.NotNull(journal);
        Assert.Equal(result.Backup, journal.Backup);
        Assert.Equal(2, journal.Record.Files.Length);
        journal.Undo(default);
        Assert.False(File.Exists(Path.Combine(local, Missing)));
        Assert.Empty(File.ReadAllBytes(empty));
        Assert.Equal(original, RepairTarget.Fingerprint(local, default, allContents: true));
        Assert.Empty(RepairJournal.Interrupted(temp.Mods, default));
    }

    [Fact]
    public async Task InstallerSnapshotWorksAndPendingJournalCanBeRecovered()
    {
        using var temp = new PackWorkspace();
        var local = Path.Combine(temp.Mods, Folder);
        var incoming = Path.Combine(temp.Root, "下载", Folder);
        Save(local, "config.toml", Config);
        Save(local, "mod.json", Metadata());
        Archive(local, Anchor);
        Archive(local, Missing);
        var original = ModUpdater.ReadCandidate(local);
        Save(incoming, "config.toml", Config);
        Directory.CreateDirectory(Path.Combine(incoming, "rom", "objset"));
        File.Copy(Path.Combine(local, Anchor), Path.Combine(incoming, Anchor));
        string snapshot;
        using (var staged = ModTransferInstaller.Prepare([incoming], temp.Mods, null, default))
            snapshot = staged.Replace(local, original.Original, original.Metadata, default);
        Assert.False(File.Exists(Path.Combine(local, Missing)));
        var result = await Repair(temp);
        Assert.True(result.State == BatchState.Succeeded, result.Message);
        Assert.Equal(File.ReadAllBytes(Path.Combine(snapshot, Missing)), File.ReadAllBytes(Path.Combine(local, Missing)));

        // Simulate a crash after moving the new file but before finalizing the receipt.
        var journal = Path.GetDirectoryName(result.Backup)!;
        File.Move(Path.Combine(journal, "repair.json"), Path.Combine(journal, "pending.json"));
        Assert.Equal(BatchState.NeedsReview, (await Repair(temp)).State);
        var pending = Assert.Single(RepairJournal.Interrupted(temp.Mods, default));
        Assert.Equal(local, RepairJournal.Recover(pending, default));
        Assert.False(File.Exists(Path.Combine(local, Missing)));
        Assert.True(File.Exists(Path.Combine(snapshot, Missing)));
        Assert.Empty(RepairJournal.Interrupted(temp.Mods, default));
    }

    [Theory]
    [InlineData("rom/sound/se/menu.wav", true)]
    [InlineData("rom/sound/se/menu.wav", false)]
    [InlineData("rom/sound/bgm/menu.wav", true)]
    [InlineData("rom/sound/song/menu.wav", true)]
    public async Task RestoresOnlyDecodableNonSongAudio(string file, bool complete)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp, "https://gamebanana.com/sounds/123");
        var original = Save(saved, file, "");
        // 10 ms of silent 8 kHz mono PCM test data.
        using (var writer = new BinaryWriter(File.Create(original)))
        {
            writer.Write("RIFF"u8);
            writer.Write(196);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(160);
            writer.Write(new byte[complete ? 160 : 32]);
        }
        var output = Save(local, file, "");
        var result = await Repair(temp);
        if (complete && !file.Contains("/song/"))
        {
            Assert.True(result.State == BatchState.Succeeded, result.Message);
            Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(output));
        }
        else
        {
            Assert.Equal(BatchState.NeedsReview, result.State);
            Assert.Empty(File.ReadAllBytes(output));
            Untouched(temp, local);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsLinksInsideEitherResourceTreeWhenSupported(bool inBackup)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp);
        var extra = Save(temp.Root, "other/item.farc", "personal file");
        try
        {
            if (inBackup)
                File.CreateSymbolicLink(Path.Combine(saved, "rom", "objset", "other.farc"), extra);
            else
                Directory.CreateSymbolicLink(Path.Combine(local, "rom", "objset", "linked"), Path.GetDirectoryName(extra)!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException ||
            ex is IOException io && (io.HResult & 0xffff) == 1314)
        {
            // Some Windows test hosts disallow creating symbolic links.
            return;
        }
        Assert.Equal(BatchState.NeedsReview, (await Repair(temp)).State);
        Assert.Equal("personal file", File.ReadAllText(extra));
        Untouched(temp, local);
    }

    [Fact]
    public async Task NoMatchingBackupDoesNotReadLockedModOrOtherPackages()
    {
        using var temp = new PackWorkspace();
        var local = Path.Combine(temp.Mods, Folder);
        using var locked = File.Open(Save(local, "config.toml", ""), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(BatchState.Skipped, (await Repair(temp)).State);
        Save(Path.GetDirectoryName(Backup(temp))!, "unrelated/mod.json", "invalid metadata");
        Assert.Equal(BatchState.Skipped, (await Repair(temp)).State);
        Untouched(temp, local);
    }

    [Theory]
    [InlineData("../Other")]
    [InlineData("Other/Mod")]
    [InlineData("Other\\Mod")]
    [InlineData("..")]
    [InlineData("Mod.")]
    [InlineData("Mod:home")]
    public async Task RejectsPathsOutsideTheRequestedMod(string folder)
    {
        using var temp = new PackWorkspace();
        var result = await ModBatchRepair.RunAsync(temp.Mods, folder, null, default);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.False(result.Changed);
    }

    [Fact]
    public async Task KeepsAnExplicitMountAndUsesOnlyMatchingReleasesAcrossBackupFormats()
    {
        using var temp = new PackWorkspace();
        var local = Path.Combine(temp.Mods, Folder);
        var saved = Backup(temp);
        var legacy = Backup(temp, "20260403");
        var differentVersion = Backup(temp, "20260406");
        const string anchor = "content/" + Anchor;
        const string asset = "content/" + Missing;
        var config = Config.Replace("['.']", "['content']");
        foreach (var root in new[] { saved, local, legacy, differentVersion })
        {
            Save(root, "mod.json", Metadata());
            Save(root, "config.toml", root == differentVersion
                ? config.Replace("1.2", "1.1").Replace("true", "false") : config);
            Directory.CreateDirectory(Path.Combine(root, "content", "rom", "objset"));
        }
        Archive(saved, anchor);
        Archive(saved, asset);
        File.Copy(Path.Combine(saved, anchor), Path.Combine(local, anchor));
        File.Copy(Path.Combine(saved, anchor), Path.Combine(legacy, anchor));
        File.Copy(Path.Combine(saved, asset), Path.Combine(legacy, asset));
        Save(differentVersion, asset, "different content");
        var result = await Repair(temp);
        Assert.True(result.State == BatchState.Succeeded, result.Message);
        Assert.Equal(File.ReadAllBytes(Path.Combine(saved, asset)), File.ReadAllBytes(Path.Combine(local, asset)));
        Assert.Equal(config, File.ReadAllText(Path.Combine(local, "config.toml")));
        Assert.False(Directory.Exists(Path.Combine(local, "rom")));
    }

    [Fact]
    public async Task WrongVersionNeverActsAsSource()
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp);
        Save(saved, "config.toml", Config.Replace("1.2", "1.20"));
        var result = await Repair(temp);
        Assert.Equal(BatchState.Skipped, result.State);
        Assert.Contains("版本", result.Message);
        Untouched(temp, local);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("page")]
    [InlineData("conflicting-id")]
    [InlineData("no-page")]
    [InlineData("no-version")]
    [InlineData("unknown-version")]
    [InlineData("no-name")]
    [InlineData("date")]
    [InlineData("commented-option")]
    [InlineData("song-category")]
    [InlineData("settings")]
    [InlineData("author")]
    [InlineData("customized")]
    [InlineData("partial")]
    [InlineData("broken")]
    [InlineData("embedded-code")]
    [InlineData("no-anchor")]
    [InlineData("broken-anchor")]
    [InlineData("loader")]
    [InlineData("multi-source")]
    public async Task RefusesAmbiguousOrUnsafeRepairs(string issue)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp);
        switch (issue)
        {
            case "provider": Save(saved, "mod.json", Metadata(Diva)); break;
            case "page": Save(saved, "mod.json", Metadata(Page + "4")); break;
            case "conflicting-id": Save(local, "mod.json", """{"homepage":"https://gamebanana.com/mods/123","id":123}"""); break;
            case "no-page": File.Delete(Path.Combine(saved, "mod.json")); break;
            case "no-version": Save(local, "config.toml", Config.Replace("1.2", "")); break;
            case "unknown-version":
                foreach (var root in new[] { saved, local })
                    Save(root, "config.toml", Config.Replace("1.2", "unknown"));
                break;
            case "no-name": Save(local, "config.toml", Config.Replace("衣服", "")); break;
            case "date": Save(saved, "mod.json", Metadata(day: 2)); break;
            case "commented-option":
                foreach (var root in new[] { saved, local })
                    Save(root, "config.toml", Config + "# include = ['variant']\n");
                break;
            case "song-category":
                foreach (var root in new[] { saved, local })
                    Save(root, "mod.json", Metadata().Replace("Module", "Song"));
                break;
            case "settings": Save(local, "config.toml", Config + "color='red'\n"); break;
            case "author": Save(saved, "config.toml", Config.Replace("作者", "原作者")); break;
            case "customized": FlipByte(Path.Combine(local, Anchor)); break;
            case "partial": Save(saved, Anchor, ""); break;
            case "broken": Save(saved, Missing, "FArc_bad"); break;
            case "embedded-code": Archive(saved, Missing, "bad.dll"); break;
            case "no-anchor": File.Delete(Path.Combine(local, Anchor)); break;
            case "broken-anchor":
                foreach (var root in new[] { saved, local })
                    Save(root, Anchor, "not an archive");
                break;
            case "loader": Save(temp.Root, "config.toml", "priority = ['Another']\n"); break;
            case "multi-source":
                var second = Backup(temp, "20260405-030405-123456789a");
                foreach (var file in new[] { "config.toml", "mod.json", Anchor, Missing })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(second, file))!);
                    File.Copy(Path.Combine(saved, file), Path.Combine(second, file));
                }
                FlipByte(Path.Combine(second, Missing));
                break;
        }
        var original = RepairTarget.Fingerprint(local, default, allContents: true);
        var result = await Repair(temp);
        Assert.True(result.State == BatchState.NeedsReview, result.Message);
        Assert.False(result.Changed);
        Assert.Equal(original, RepairTarget.Fingerprint(local, default, allContents: true));
        Untouched(temp, local);
    }

    [Theory]
    [InlineData("plugin.dll")]
    [InlineData("setup.cmd")]
    [InlineData("script.lua")]
    [InlineData("rom/mod_pv_db.txt")]
    [InlineData("rom/script/foo.dsc")]
    [InlineData("rom/sound/song/voice.ogg")]
    [InlineData("rom/2d/spr_sel_pv001.farc")]
    [InlineData("rom/objset/optional.farc")]
    [InlineData("rom/objset/extra/alternate.farc")]
    [InlineData("禁用/rom/objset/item.farc")]
    [InlineData("rom/objset/setting.ini")]
    [InlineData("rom/objset/user.bin")]
    public async Task NeverRestoresPluginScriptSongSettingOrOptionalFile(string file)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp);
        Save(saved, file, "dummy");
        Assert.Equal(BatchState.NeedsReview, (await Repair(temp)).State);
        Assert.False(File.Exists(Path.Combine(local, file)));
        Untouched(temp, local);
    }

    [Theory]
    [InlineData("false", "['.']", "[]")]
    [InlineData("true", "['.', 'extra']", "[]")]
    [InlineData("true", "[]", "[]")]
    [InlineData("true", "['.']", "['plugin.dll']")]
    [InlineData("true", "['disabled']", "[]")]
    public async Task RefusesDisabledMultipleOrCodeMounts(string enabled, string include, string dll)
    {
        using var temp = new PackWorkspace();
        var config = $"name='衣服'\nversion=1.20\nenabled={enabled}\ninclude={include}\ndll={dll}\n";
        var (local, _) = Prepare(temp, config: config);
        Assert.Equal(BatchState.NeedsReview, (await Repair(temp)).State);
        Untouched(temp, local);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task LoneEmptyFileRequiresAnExactReleaseStamp(int day, bool succeeded)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp, day: day);
        File.Delete(Path.Combine(saved, Anchor));
        File.Delete(Path.Combine(local, Anchor));
        var dest = Save(local, Missing, "");
        var result = await Repair(temp);
        Assert.Equal(succeeded ? BatchState.Succeeded : BatchState.NeedsReview, result.State);
        Assert.Equal(result.Changed, new FileInfo(dest).Length > 0);
    }

    private static void FlipByte(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
    }

    private sealed class OnCommit(Action action) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.Contains("复核"))
                action();
        }
    }

    [Theory]
    [InlineData("source")]
    [InlineData("anchor")]
    [InlineData("install")]
    [InlineData("loader")]
    public async Task RechecksInputsBeforeCommit(string race)
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp);
        var progress = new OnCommit(() =>
        {
            switch (race)
            {
                case "source": FlipByte(Path.Combine(saved, Missing)); break;
                case "anchor": FlipByte(Path.Combine(local, Anchor)); break;
                case "install": Save(local, Missing, "personal file"); break;
                case "loader": Save(temp.Root, "config.toml", "enabled = false\n"); break;
            }
        });
        var result = await Repair(temp, progress);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.False(result.Changed);
        if (race == "install")
            Assert.Equal("personal file", File.ReadAllText(Path.Combine(local, Missing)));
        else
            Untouched(temp, local);
    }

    [Fact]
    public async Task CancellationStopsBeforeWriting()
    {
        using var temp = new PackWorkspace();
        var (local, _) = Prepare(temp);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Repair(temp, new OnCommit(cts.Cancel), cts.Token));
        Untouched(temp, local);
    }

    [Fact]
    public async Task FailureReplacingSecondFileRollsBackFirstFile()
    {
        using var temp = new PackWorkspace();
        var (local, saved) = Prepare(temp);
        Archive(saved, Empty);
        using var locked = File.Open(Save(local, Empty, ""), FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = await Repair(temp);
        Assert.Equal(BatchState.Failed, result.State);
        Assert.Contains("已回滚", result.Message);
        Assert.False(result.Changed);
        Assert.False(File.Exists(Path.Combine(local, Missing)));
        Assert.Equal(0, locked.Length);
        Assert.Empty(RepairJournal.Interrupted(temp.Mods, default));
    }
}
