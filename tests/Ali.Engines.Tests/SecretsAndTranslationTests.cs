using Tli.Engines.Secrets;
using Tli.Engines.Translation;

namespace Tli.Engines.Tests;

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
        var store = new WindowsCredentialStore("TLI.TestPrefix:");
        string text = store.ToString();

        Assert.Equal(nameof(WindowsCredentialStore), text);
        Assert.DoesNotContain("TLI.TestPrefix:", text);
    }

    [Fact]
    public void WindowsCredentialStore_SetEmptyValue_ThrowsWithoutLeaking()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new WindowsCredentialStore($"TLI.Test.{Guid.NewGuid():N}:");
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

        string prefix = $"TLI.Test.{Guid.NewGuid():N}:";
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

        var store = new WindowsCredentialStore($"TLI.Test.{Guid.NewGuid():N}:");
        Assert.Null(store.Get("MissingKey"));
        Assert.False(store.Exists("MissingKey"));
        Assert.False(store.Delete("MissingKey"));
    }
}
