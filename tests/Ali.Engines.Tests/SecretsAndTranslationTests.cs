using System.Reflection;
using System.Text.Json;
using Ali.Engines.Cohere;
using Ali.Engines.Secrets;
using Ali.Engines.Translation;

namespace Ali.Engines.Tests;

public sealed class SecretsAndTranslationTests
{
    [Fact]
    public async Task NullTranslator_IsDisabled_ReturnsNull_NoExternalTransfer()
    {
        var translator = NullTranslationProvider.Instance;

        Assert.False(translator.IsEnabled);
        Assert.False(translator.SendsDataExternally);
        Assert.False(string.IsNullOrWhiteSpace(translator.Name));

        string? result = await translator.TranslateAsync("Hello world", "en", "ko", CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public void WindowsCredentialStore_ToString_DoesNotExposeSecrets()
    {
        var store = new WindowsCredentialStore("ALI.TestPrefix:");
        string text = store.ToString();

        Assert.Equal(nameof(WindowsCredentialStore), text);
        Assert.DoesNotContain("ALI.TestPrefix:", text);
    }

    [Fact]
    public void WindowsCredentialStore_SetEmptyValue_ThrowsWithoutLeaking()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new WindowsCredentialStore($"ALI.Test.{Guid.NewGuid():N}:");
        var ex = Assert.Throws<ArgumentException>(() => store.Set("dummy-key", "   "));

        Assert.DoesNotContain("dummy-key", ex.Message);
    }

    [Fact]
    public void WindowsCredentialStore_IsolatedRoundTrip_SetGetExistsDelete()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string prefix = $"ALI.Test.{Guid.NewGuid():N}:";
        var store = new WindowsCredentialStore(prefix);
        const string key = "SonioxApiKey";
        const string secret = "test-secret-value-not-real-key-98765";

        try
        {
            Assert.False(store.Exists(key));
            Assert.Null(store.Get(key));

            store.Set(key, secret);

            Assert.True(store.Exists(key));
            Assert.Equal(secret, store.Get(key));
            Assert.DoesNotContain(secret, store.ToString());

            Assert.True(store.Delete(key));
            Assert.False(store.Exists(key));
            Assert.Null(store.Get(key));
            Assert.False(store.Delete(key));
        }
        finally
        {
            store.Delete(key);
        }
    }

    [Fact]
    public void WindowsCredentialStore_MissingKey_ReturnsNull()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new WindowsCredentialStore($"ALI.Test.{Guid.NewGuid():N}:");
        Assert.Null(store.Get("MissingKey"));
        Assert.False(store.Exists("MissingKey"));
        Assert.False(store.Delete("MissingKey"));
    }

    [Fact]
    public void SecretKeys_UseAliPrimaryAndLegacyTliKeyNames()
    {
        Assert.Equal("ALI:SonioxApiKey", SecretKeys.SonioxApiKey);
        Assert.Equal("TLI:SonioxApiKey", SecretKeys.LegacySonioxApiKey);
    }

    [Fact]
    public void SecretKeys_RemoteServerToken_MatchesContractAndRoundTripsInStore()
    {
        Assert.Equal("ALI:RemoteServerToken", SecretKeys.RemoteServerToken);

        var store = new InMemorySecretStore();
        const string token = "ali_live_0123456789abcdef_XYZ";

        Assert.False(store.Exists(SecretKeys.RemoteServerToken));
        Assert.Null(store.Get(SecretKeys.RemoteServerToken));

        store.Set(SecretKeys.RemoteServerToken, token);

        Assert.True(store.Exists(SecretKeys.RemoteServerToken));
        Assert.Equal(token, store.Get(SecretKeys.RemoteServerToken));
        Assert.True(store.Delete(SecretKeys.RemoteServerToken));
        Assert.False(store.Exists(SecretKeys.RemoteServerToken));
        Assert.Null(store.Get(SecretKeys.RemoteServerToken));
        Assert.False(store.Delete(SecretKeys.RemoteServerToken));
    }

    [Theory]
    [InlineData("ali_live_0123456789abcdef_XYZ.~+/-")]
    [InlineData("a")]
    [InlineData("bearer_token_123")]
    public void RemoteTokenFormat_IsValid_AcceptsAllowedTokens(string token)
    {
        Assert.True(RemoteTokenFormat.IsValid(token));
    }

    [Fact]
    public void RemoteTokenFormat_IsValid_Enforces512CharLimit()
    {
        Assert.True(RemoteTokenFormat.IsValid(new string('a', RemoteTokenFormat.MaxLength)));
        Assert.False(RemoteTokenFormat.IsValid(new string('a', RemoteTokenFormat.MaxLength + 1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bearer ali_live_123")]
    [InlineData("bearer ali_live_123")]
    [InlineData("BEARER ali_live_123")]
    [InlineData("Bearer ")]
    [InlineData(" ali_live_123")]
    [InlineData("ali_live_123 ")]
    [InlineData("ali live 123")]
    [InlineData("ali\tlive")]
    [InlineData("ali\nlive")]
    [InlineData("ali\rlive")]
    [InlineData("ali\r\nlive")]
    [InlineData("ali\0live")]
    [InlineData("ali\u001Flive")]
    [InlineData("ali\u007Flive")]
    [InlineData("ali\"live")]
    [InlineData("ali'live")]
    [InlineData("ali=live")]
    [InlineData("ali:live")]
    [InlineData("ali_토큰")]
    [InlineData("ali_é")]
    [InlineData("ali\u00A0live")]
    public void RemoteTokenFormat_IsValid_RejectsInvalidTokens(string? token)
    {
        Assert.False(RemoteTokenFormat.IsValid(token));
    }

    [Fact]
    public void RemoteTokenFormat_InvalidTokenNotice_IsFixedText()
    {
        Assert.Equal(
            "원격 서버 토큰 형식이 올바르지 않습니다 — 공백·줄바꿈·'Bearer ' 접두사 없이 토큰 값만 입력하세요.",
            RemoteTokenFormat.InvalidTokenNotice);
    }

    [Fact]
    public void CohereRemoteOptions_HasNoTokenMembers_AndToStringDoesNotExposeDetails()
    {
        var options = new CohereRemoteOptions
        {
            Endpoint = new Uri("wss://ali.oddlink.kr/ws/transcribe"),
            SourceLanguageHint = "en",
            TargetLanguage = "ko",
        };

        string text = options.ToString();
        Assert.Equal(nameof(CohereRemoteOptions), text);
        Assert.DoesNotContain("ali.oddlink.kr", text);
        Assert.DoesNotContain("wss://", text);

        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assert.DoesNotContain(typeof(CohereRemoteOptions).GetProperties(flags),
            p => p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)
                 || p.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(CohereRemoteOptions).GetFields(flags),
            f => f.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)
                 || f.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CohereRemoteProtocol_BuildPingJson_AndParsePong_MatchContract()
    {
        string pingJson = CohereRemoteProtocol.BuildPingJson();
        Assert.Equal("{\"type\":\"ping\"}", pingJson);

        using var pingDoc = JsonDocument.Parse(pingJson);
        Assert.Equal("ping", pingDoc.RootElement.GetProperty("type").GetString());

        var pong = CohereRemoteProtocol.ParseServerMessage("{\"type\":\"pong\"}");
        Assert.Equal("pong", pong.Type);
        Assert.Null(pong.SentenceId);
        Assert.Null(pong.SourceText);
        Assert.Null(pong.SourceLanguage);
        Assert.Null(pong.SourceState);
        Assert.Null(pong.TargetText);
        Assert.Null(pong.TranslationState);
        Assert.Null(pong.Message);

        var upperPong = CohereRemoteProtocol.ParseServerMessage("{\"type\":\"PONG\"}");
        Assert.Equal("pong", upperPong.Type);
    }

    [Fact]
    public void SecretMigration_CopiesLegacyKeyOnce_PreservesLegacy_AndBlocksZombieResurrection()
    {
        var store = new InMemorySecretStore();
        store.Set(SecretKeys.LegacySonioxApiKey, "sk-legacy-123");
        var migrated = false;

        var firstCopied = SecretMigration.MigrateLegacySonioxKey(store, () => migrated, () => migrated = true);

        Assert.True(firstCopied);
        Assert.True(migrated);
        Assert.Equal("sk-legacy-123", store.Get(SecretKeys.SonioxApiKey));
        Assert.Equal("sk-legacy-123", store.Get(SecretKeys.LegacySonioxApiKey));

        // 사용자가 ALI 키를 삭제하고 재실행해도 마커 때문에 TLI 키가 다시 살아나지 않는다.
        Assert.True(store.Delete(SecretKeys.SonioxApiKey));
        var secondCopied = SecretMigration.MigrateLegacySonioxKey(store, () => migrated, () => migrated = true);

        Assert.False(secondCopied);
        Assert.False(store.Exists(SecretKeys.SonioxApiKey));
        Assert.Equal("sk-legacy-123", store.Get(SecretKeys.LegacySonioxApiKey));
    }

    [Fact]
    public void SecretMigration_WhenAliKeyAlreadyExists_DoesNotOverwrite_AndMarksMigrated()
    {
        var store = new InMemorySecretStore();
        store.Set(SecretKeys.LegacySonioxApiKey, "sk-old");
        store.Set(SecretKeys.SonioxApiKey, "sk-new");
        var migrated = false;

        var copied = SecretMigration.MigrateLegacySonioxKey(store, () => migrated, () => migrated = true);

        Assert.False(copied);
        Assert.True(migrated);
        Assert.Equal("sk-new", store.Get(SecretKeys.SonioxApiKey));

        store.Delete(SecretKeys.SonioxApiKey);
        Assert.False(SecretMigration.MigrateLegacySonioxKey(store, () => migrated, () => migrated = true));
        Assert.False(store.Exists(SecretKeys.SonioxApiKey));
    }

    [Fact]
    public void SecretMigration_WhenStoreFails_DoesNotMarkMigrated_AndRetriesOnNextRun()
    {
        var store = new InMemorySecretStore { ThrowOnAccess = true };
        store.Seed(SecretKeys.LegacySonioxApiKey, "sk-legacy-retry");
        var migrated = false;

        Assert.Throws<InvalidOperationException>(() =>
            SecretMigration.MigrateLegacySonioxKey(store, () => migrated, () => migrated = true));
        Assert.False(migrated);

        store.ThrowOnAccess = false;
        var copied = SecretMigration.MigrateLegacySonioxKey(store, () => migrated, () => migrated = true);

        Assert.True(copied);
        Assert.True(migrated);
        Assert.Equal("sk-legacy-retry", store.Get(SecretKeys.SonioxApiKey));
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _items = new();
        public bool ThrowOnAccess { get; set; }

        public void Seed(string key, string value) => _items[key] = value;

        public string? Get(string key)
        {
            if (ThrowOnAccess) throw new InvalidOperationException("store unavailable");
            return _items.GetValueOrDefault(key);
        }

        public void Set(string key, string value)
        {
            if (ThrowOnAccess) throw new InvalidOperationException("store unavailable");
            _items[key] = value;
        }

        public bool Delete(string key)
        {
            if (ThrowOnAccess) throw new InvalidOperationException("store unavailable");
            return _items.Remove(key);
        }

        public bool Exists(string key)
        {
            if (ThrowOnAccess) throw new InvalidOperationException("store unavailable");
            return _items.ContainsKey(key);
        }
    }
}
