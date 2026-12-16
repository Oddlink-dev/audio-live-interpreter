using System.Text.Json;

namespace Ali.Core.Settings;

public sealed record AppDataMigrationResult(bool SettingsMigrationFailed, bool CopiedAudioRestore);

/// <summary>
/// 구 TLI(%AppData%\TLI) 설정 및 오디오 복구 파일을 ALI(%AppData%\ALI)로 1회 원자적 이관한다.
/// 구 TLI settings.json 원본은 롤백 가능성을 위해 삭제하지 않고 보존한다.
/// </summary>
public static class LegacyTliMigration
{
    public const string MarkerFileName = ".tli-migrated";
    private const string SettingsFileName = "settings.json";
    private const string AudioRestoreFileName = "audio-restore.json";

    private static readonly JsonSerializerOptions MarkerOptions = new()
    {
        WriteIndented = true,
    };

    private sealed record MigrationMarker
    {
        public bool SettingsMigrated { get; init; }
        public bool SecretMigrated { get; init; }
        public DateTimeOffset? MigratedAtUtc { get; init; }
    }

    /// <summary>
    /// TLI 앱 데이터를 ALI 디렉터리로 이관한다.
    /// 이미 마커에 SettingsMigrated가 기록되었거나 ALI settings.json이 있으면 덮어쓰지 않고 마커만 보정한다.
    /// settings.json 복사 실패 시 마커를 기록하지 않고 SettingsMigrationFailed = true를 반환해 다음 실행에서 재시도한다.
    /// </summary>
    public static AppDataMigrationResult MigrateAppData(string aliDirectory, string legacyTliDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyTliDirectory);

        var marker = ReadMarker(aliDirectory);
        var aliSettings = Path.Combine(aliDirectory, SettingsFileName);
        var legacySettings = Path.Combine(legacyTliDirectory, SettingsFileName);
        var settingsMigrationFailed = false;

        if (!marker.SettingsMigrated)
        {
            if (File.Exists(aliSettings))
            {
                TryUpdateMarker(aliDirectory, current => current with
                {
                    SettingsMigrated = true,
                    MigratedAtUtc = DateTimeOffset.UtcNow,
                });
            }
            else if (File.Exists(legacySettings))
            {
                var tempSettings = $"{aliSettings}.{Guid.NewGuid():N}.tmp";
                try
                {
                    Directory.CreateDirectory(aliDirectory);
                    CopyFileAtomic(legacySettings, aliSettings, tempSettings, overwrite: false);
                    TryUpdateMarker(aliDirectory, current => current with
                    {
                        SettingsMigrated = true,
                        MigratedAtUtc = DateTimeOffset.UtcNow,
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (File.Exists(aliSettings))
                    {
                        TryUpdateMarker(aliDirectory, current => current with
                        {
                            SettingsMigrated = true,
                            MigratedAtUtc = DateTimeOffset.UtcNow,
                        });
                    }
                    else
                    {
                        settingsMigrationFailed = true;
                    }
                }
                finally
                {
                    TryDeleteFile(tempSettings);
                }
            }
        }

        var copiedAudioRestore = false;
        var aliRestore = Path.Combine(aliDirectory, AudioRestoreFileName);
        var legacyRestore = Path.Combine(legacyTliDirectory, AudioRestoreFileName);
        if (!File.Exists(aliRestore) && File.Exists(legacyRestore))
        {
            var tempRestore = $"{aliRestore}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(aliDirectory);
                CopyFileAtomic(legacyRestore, aliRestore, tempRestore, overwrite: false);
                copiedAudioRestore = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 오디오 복구 상태 파일 이관 실패가 앱 시작을 막지 않게 한다.
            }
            finally
            {
                TryDeleteFile(tempRestore);
            }
        }

        return new AppDataMigrationResult(settingsMigrationFailed, copiedAudioRestore);
    }

    /// <summary>이번 실행에서 이관된 audio-restore.json이 완전히 복구된 뒤 레거시 복구 파일을 best-effort 정리한다.</summary>
    public static bool TryCleanupLegacyAudioRestore(string legacyTliDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyTliDirectory);

        var legacyRestore = Path.Combine(legacyTliDirectory, AudioRestoreFileName);
        if (!File.Exists(legacyRestore)) return false;

        try
        {
            File.Delete(legacyRestore);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsSecretMigrationCompleted(string aliDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliDirectory);
        return ReadMarker(aliDirectory).SecretMigrated;
    }

    public static void MarkSecretMigrated(string aliDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliDirectory);
        UpdateMarker(aliDirectory, current => current with
        {
            SecretMigrated = true,
            MigratedAtUtc = DateTimeOffset.UtcNow,
        });
    }

    private static void CopyFileAtomic(string sourcePath, string destinationPath, string tempPath, bool overwrite)
    {
        using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(target);
            target.Flush(flushToDisk: true);
        }

        File.Move(tempPath, destinationPath, overwrite);
    }

    private static MigrationMarker ReadMarker(string aliDirectory)
    {
        var markerPath = Path.Combine(aliDirectory, MarkerFileName);
        if (!File.Exists(markerPath)) return new MigrationMarker();

        try
        {
            using var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize<MigrationMarker>(stream, MarkerOptions) ?? new MigrationMarker();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new MigrationMarker();
        }
    }

    private static void TryUpdateMarker(string aliDirectory, Func<MigrationMarker, MigrationMarker> transform)
    {
        try
        {
            UpdateMarker(aliDirectory, transform);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 대상 파일이 이미 배치된 뒤 마커 기록만 실패한 경우에는 시작을 막지 않는다.
        }
    }

    private static void UpdateMarker(string aliDirectory, Func<MigrationMarker, MigrationMarker> transform)
    {
        Directory.CreateDirectory(aliDirectory);
        var markerPath = Path.Combine(aliDirectory, MarkerFileName);
        var updated = transform(ReadMarker(aliDirectory));
        var tempPath = $"{markerPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(updated, MarkerOptions));
            File.Move(tempPath, markerPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
