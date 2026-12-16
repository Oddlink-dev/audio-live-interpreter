using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace Ali.Engines.Secrets;

public static class SecretKeys
{
    public const string SonioxApiKey = "ALI:SonioxApiKey";
    public const string LegacySonioxApiKey = "TLI:SonioxApiKey";
    public const string RemoteServerToken = "ALI:RemoteServerToken";
}

/// <summary>원격 Cohere 서버 Bearer 토큰 형식 검증기.</summary>
public static class RemoteTokenFormat
{
    public const int MaxLength = 512;
    public const string InvalidTokenNotice = "원격 서버 토큰 형식이 올바르지 않습니다 — 공백·줄바꿈·'Bearer ' 접두사 없이 토큰 값만 입력하세요.";

    /// <summary>토큰이 1..512자 ASCII [A-Za-z0-9._~+/-]이고 공백·제어문자·'Bearer ' 접두사가 없는지 검증한다.</summary>
    public static bool IsValid(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxLength)
        {
            return false;
        }

        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (char c in token)
        {
            if (!IsAllowedTokenChar(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedTokenChar(char c) =>
        c is (>= 'A' and <= 'Z')
            or (>= 'a' and <= 'z')
            or (>= '0' and <= '9')
            or '.' or '_' or '~' or '+' or '/' or '-';
}

/// <summary>
/// 구 TLI 자격 증명을 ALI 키로 최대 1회 이관한다.
/// 마커가 완료 상태면 사용자가 이후 키를 삭제해도 레거시 키를 다시 복사하지 않는다.
/// </summary>
public static class SecretMigration
{
    public static bool MigrateLegacySonioxKey(ISecretStore store, Func<bool> isAlreadyMigrated, Action markMigrated)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(isAlreadyMigrated);
        ArgumentNullException.ThrowIfNull(markMigrated);

        if (isAlreadyMigrated()) return false;

        var copied = false;
        if (!store.Exists(SecretKeys.SonioxApiKey))
        {
            var legacy = store.Get(SecretKeys.LegacySonioxApiKey);
            if (!string.IsNullOrWhiteSpace(legacy))
            {
                store.Set(SecretKeys.SonioxApiKey, legacy);
                copied = true;
            }
        }

        markMigrated();
        return copied;
    }
}

/// <summary>API 키 등 민감 정보 저장소 인터페이스. 값 자체를 로그·예외·ToString에 노출하지 않는다.</summary>
public interface ISecretStore
{
    string? Get(string key);
    void Set(string key, string value);
    bool Delete(string key);
    bool Exists(string key);
}

/// <summary>Windows Credential Manager(사용자 프로파일 범위) 기반 시크릿 저장소.</summary>
public sealed class WindowsCredentialStore : ISecretStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2; // 현재 로그인 사용자의 로컬 PC 저장소
    private const int ErrorNotFound = 1168;

    private readonly string _targetPrefix;

    public WindowsCredentialStore(string targetPrefix = "")
    {
        _targetPrefix = targetPrefix ?? string.Empty;
    }

    public string? Get(string key)
    {
        EnsureWindows();
        string targetName = BuildTargetName(key);

        if (!CredReadW(targetName, CredTypeGeneric, 0, out nint credPtr))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound)
            {
                return null;
            }

            throw new InvalidOperationException($"자격 증명 조회에 실패했습니다 (키: {key}, 오류 코드: {err}).");
        }

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == nint.Zero || cred.CredentialBlobSize == 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(cred.CredentialBlob, (int)(cred.CredentialBlobSize / 2));
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    public void Set(string key, string value)
    {
        EnsureWindows();
        string targetName = BuildTargetName(key);

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("시크릿 값은 비어 있을 수 없습니다.", nameof(value));
        }

        byte[] bytes = Encoding.Unicode.GetBytes(value);
        nint blobPtr = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            var cred = new NativeCredential
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = targetName,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = Environment.UserName
            };

            if (!CredWriteW(ref cred, 0))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"자격 증명 저장에 실패했습니다 (키: {key}, 오류 코드: {err}).");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            Marshal.FreeCoTaskMem(blobPtr);
        }
    }

    public bool Delete(string key)
    {
        EnsureWindows();
        string targetName = BuildTargetName(key);

        if (CredDeleteW(targetName, CredTypeGeneric, 0))
        {
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        if (err == ErrorNotFound)
        {
            return false;
        }

        throw new InvalidOperationException($"자격 증명 삭제에 실패했습니다 (키: {key}, 오류 코드: {err}).");
    }

    public bool Exists(string key)
    {
        EnsureWindows();
        string targetName = BuildTargetName(key);

        if (!CredReadW(targetName, CredTypeGeneric, 0, out nint credPtr))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound)
            {
                return false;
            }

            throw new InvalidOperationException($"자격 증명 확인에 실패했습니다 (키: {key}, 오류 코드: {err}).");
        }

        CredFree(credPtr);
        return true;
    }

    public override string ToString() => nameof(WindowsCredentialStore);

    private string BuildTargetName(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("시크릿 키는 비어 있을 수 없습니다.", nameof(key));
        }

        return string.IsNullOrEmpty(_targetPrefix) ? key : _targetPrefix + key;
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Credential Manager는 Windows 환경에서만 지원됩니다.");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, uint type, uint reservedFlag, out nint credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW([In] ref NativeCredential userCredential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(nint buffer);
}
