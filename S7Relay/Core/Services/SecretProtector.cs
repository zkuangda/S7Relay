using System.Security.Cryptography;
using System.Text;

namespace S7Relay.Core.Services;

/// <summary>
/// 使用 Windows DPAPI（CurrentUser 作用域）加密配置文件中的敏感凭据（如 MySQL 密码），
/// 同时向后兼容历史明文配置。
/// </summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;
        if (plainText.StartsWith(Prefix, StringComparison.Ordinal)) return plainText;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(plainText);
            var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }
        catch
        {
            return plainText;
        }
    }

    public static string Unprotect(string? stored)
    {
        TryUnprotect(stored, out var plainText);
        return plainText;
    }

    public static bool TryUnprotect(string? stored, out string plainText)
    {
        plainText = string.Empty;
        if (string.IsNullOrEmpty(stored)) return true;
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            plainText = stored;
            return true;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(stored[Prefix.Length..]);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            plainText = Encoding.UTF8.GetString(plainBytes);
            return true;
        }
        catch
        {
            plainText = string.Empty;
            return false;
        }
    }
}
