using System.Text.Json;
using Ali.Core.Modes;
using Ali.Core.Settings;

namespace Ali.Core.Tests;

public sealed class LegacyMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ali-migration-tests-" + Guid.NewGuid());
    private string AliDir => Path.Combine(_root, "ALI");
    private string LegacyDir => Path.Combine(_root, "TLI");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void DefaultPaths_UseAliAndLegacyTliDirectories()
    {
        Assert.EndsWith(Path.Combine("ALI", "settings.json"), SettingsStore.DefaultPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("TLI", "settings.json"), SettingsStore.LegacyDefaultPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MigrateAppData_CopiesSettingsAndAudioRestore_WritesMarker_AndPreservesLegacySettings()
    {
        Directory.CreateDirectory(LegacyDir);
        var legacySettingsPath = Path.Combine(LegacyDir, "settings.json");
        var legacyRestorePath = Path.Combine(LegacyDir, "audio-restore.json");
        var expectedSettings = new AppSettings
        {
            CaptureDeviceId = "cap-1",
            RenderDeviceId = "ren-1",
            OutputMode = OutputMode.Both,
            EngineId = "soniox",
            CaptionFontSize = 26,
            SourceLanguageHint = "ja",
            TargetLanguage = "en",
            SonioxModel = "stt-rt-v6",
        };
        new SettingsStore(legacySettingsPath).Save(expectedSettings);
        File.WriteAllText(legacyRestorePath, "{\"Multimedia\":\"spk-1\"}");

        var result = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);

        Assert.False(result.SettingsMigrationFailed);
        Assert.True(result.CopiedAudioRestore);

        var aliSettingsPath = Path.Combine(AliDir, "settings.json");
        var aliRestorePath = Path.Combine(AliDir, "audio-restore.json");
        var markerPath = Path.Combine(AliDir, LegacyTliMigration.MarkerFileName);

        Assert.True(File.Exists(aliSettingsPath));
        Assert.Equal(expectedSettings, new SettingsStore(aliSettingsPath).Load());
        Assert.True(File.Exists(aliRestorePath));
        Assert.Equal("{\"Multimedia\":\"spk-1\"}", File.ReadAllText(aliRestorePath));
        Assert.True(File.Exists(markerPath));

        using var markerDoc = JsonDocument.Parse(File.ReadAllText(markerPath));
        Assert.True(markerDoc.RootElement.GetProperty("SettingsMigrated").GetBoolean());
        Assert.False(markerDoc.RootElement.GetProperty("SecretMigrated").GetBoolean());

        // 원본 TLI settings.json은 롤백을 위해 반드시 보존된다.
        Assert.True(File.Exists(legacySettingsPath));
        Assert.Empty(Directory.GetFiles(AliDir, "*.tmp"));
    }

    [Fact]
    public void MigrateAppData_WhenMarkerExists_DoesNotRecopyEvenIfAliSettingsDeleted()
    {
        Directory.CreateDirectory(LegacyDir);
        new SettingsStore(Path.Combine(LegacyDir, "settings.json")).Save(new AppSettings { EngineId = "soniox" });

        var first = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);
        Assert.False(first.SettingsMigrationFailed);

        var aliSettingsPath = Path.Combine(AliDir, "settings.json");
        File.Delete(aliSettingsPath);

        var second = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);
        Assert.False(second.SettingsMigrationFailed);
        Assert.False(File.Exists(aliSettingsPath));
    }

    [Fact]
    public void MigrateAppData_WhenAliSettingsAlreadyExists_DoesNotOverwrite_AndSetsMarker()
    {
        Directory.CreateDirectory(LegacyDir);
        Directory.CreateDirectory(AliDir);
        new SettingsStore(Path.Combine(LegacyDir, "settings.json")).Save(new AppSettings { EngineId = "soniox" });
        var aliSettingsPath = Path.Combine(AliDir, "settings.json");
        new SettingsStore(aliSettingsPath).Save(new AppSettings { EngineId = "whisper", CaptionFontSize = 22 });

        var result = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);

        Assert.False(result.SettingsMigrationFailed);
        Assert.Equal("whisper", new SettingsStore(aliSettingsPath).Load().EngineId);
        Assert.Equal(22, new SettingsStore(aliSettingsPath).Load().CaptionFontSize);
        Assert.True(File.Exists(Path.Combine(AliDir, LegacyTliMigration.MarkerFileName)));
    }

    [Fact]
    public void MigrateAppData_WhenLegacySettingsOpenWithReadWriteShare_StillCopies()
    {
        Directory.CreateDirectory(LegacyDir);
        var legacySettingsPath = Path.Combine(LegacyDir, "settings.json");
        new SettingsStore(legacySettingsPath).Save(new AppSettings { EngineId = "soniox" });

        using var shared = new FileStream(legacySettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var result = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);

        Assert.False(result.SettingsMigrationFailed);
        Assert.Equal("soniox", new SettingsStore(Path.Combine(AliDir, "settings.json")).Load().EngineId);
    }

    [Fact]
    public void MigrateAppData_WhenLegacySettingsCopyFails_DoesNotWriteMarker_AndRetriesNextRun()
    {
        Directory.CreateDirectory(LegacyDir);
        var legacySettingsPath = Path.Combine(LegacyDir, "settings.json");
        new SettingsStore(legacySettingsPath).Save(new AppSettings { EngineId = "soniox", CaptionFontSize = 28 });

        AppDataMigrationResult failed;
        using (new FileStream(legacySettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failed = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);
        }

        Assert.True(failed.SettingsMigrationFailed);
        Assert.False(File.Exists(Path.Combine(AliDir, "settings.json")));
        Assert.False(File.Exists(Path.Combine(AliDir, LegacyTliMigration.MarkerFileName)));
        if (Directory.Exists(AliDir)) Assert.Empty(Directory.GetFiles(AliDir, "*.tmp"));

        var retried = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);

        Assert.False(retried.SettingsMigrationFailed);
        Assert.True(File.Exists(Path.Combine(AliDir, "settings.json")));
        Assert.Equal(28, new SettingsStore(Path.Combine(AliDir, "settings.json")).Load().CaptionFontSize);
        Assert.True(File.Exists(Path.Combine(AliDir, LegacyTliMigration.MarkerFileName)));
    }

    [Fact]
    public void AudioRestore_SkipsWhenAliRestoreExists_AndCleanupDeletesOnlyLegacyRestore()
    {
        Directory.CreateDirectory(LegacyDir);
        Directory.CreateDirectory(AliDir);
        var legacySettings = Path.Combine(LegacyDir, "settings.json");
        var legacyRestore = Path.Combine(LegacyDir, "audio-restore.json");
        var aliRestore = Path.Combine(AliDir, "audio-restore.json");

        File.WriteAllText(legacySettings, "{}");
        File.WriteAllText(legacyRestore, "{\"Multimedia\":\"old\"}");
        File.WriteAllText(aliRestore, "{\"Multimedia\":\"current\"}");

        var result = LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);

        Assert.False(result.CopiedAudioRestore);
        Assert.Equal("{\"Multimedia\":\"current\"}", File.ReadAllText(aliRestore));
        Assert.True(LegacyTliMigration.TryCleanupLegacyAudioRestore(LegacyDir));
        Assert.False(File.Exists(legacyRestore));
        Assert.False(LegacyTliMigration.TryCleanupLegacyAudioRestore(LegacyDir));
        Assert.True(File.Exists(legacySettings));
    }

    [Fact]
    public void SecretMarker_PreservesSettingsMigratedFlagAcrossUpdates()
    {
        Directory.CreateDirectory(LegacyDir);
        File.WriteAllText(Path.Combine(LegacyDir, "settings.json"), "{}");
        LegacyTliMigration.MigrateAppData(AliDir, LegacyDir);

        Assert.False(LegacyTliMigration.IsSecretMigrationCompleted(AliDir));
        LegacyTliMigration.MarkSecretMigrated(AliDir);
        Assert.True(LegacyTliMigration.IsSecretMigrationCompleted(AliDir));

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AliDir, LegacyTliMigration.MarkerFileName)));
        Assert.True(doc.RootElement.GetProperty("SettingsMigrated").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("SecretMigrated").GetBoolean());
    }
}
