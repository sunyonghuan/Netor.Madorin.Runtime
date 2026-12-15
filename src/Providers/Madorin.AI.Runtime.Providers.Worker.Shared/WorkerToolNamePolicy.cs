using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 把 Runtime 工具名映射为模型可接受的函数名，并在响应中还原为工具 ID。
/// 与宿主 ProviderToolNamePolicy 保持一致：合法 DisplayName 直接使用；
/// 调用名风格的轻度非法名做短名化；描述性名称不压短名，回退编码 ToolId。
/// </summary>
internal static class ToolNamePolicy
{
    private const int MaximumNameLength = 64;

    public static string GetName(string toolId, string? displayName)
    {
        if (IsProviderSafe(displayName))
        {
            return displayName!;
        }

        if (IsCallNameStyle(displayName))
        {
            var sanitized = SanitizeForProvider(displayName);
            if (IsProviderSafe(sanitized))
            {
                return sanitized;
            }
        }

        return EncodeToolId(toolId);
    }

    /// <summary>历史工具调用优先沿用当前目录映射，否则按已存名称短名化或回退编码 ToolId。</summary>
    public static string GetHistoryName(
        IReadOnlyList<(string ToolId, string? DisplayName)> tools,
        string toolId,
        string storedName)
    {
        foreach (var tool in tools)
        {
            if (string.Equals(tool.ToolId, toolId, StringComparison.Ordinal))
            {
                return GetName(tool.ToolId, tool.DisplayName);
            }
        }

        if (IsProviderSafe(storedName))
        {
            return storedName;
        }

        if (IsCallNameStyle(storedName))
        {
            var sanitized = SanitizeForProvider(storedName);
            if (IsProviderSafe(sanitized))
            {
                return sanitized;
            }
        }

        return EncodeToolId(toolId);
    }

    /// <summary>按模型返回的函数名还原工具 ID；兼容直接暴露 DisplayName 的历史记录。</summary>
    public static string ResolveToolId(IReadOnlyList<(string ToolId, string? DisplayName)> tools, string providerName)
    {
        foreach (var tool in tools)
        {
            if (string.Equals(GetName(tool.ToolId, tool.DisplayName), providerName, StringComparison.Ordinal))
            {
                return tool.ToolId;
            }
        }

        foreach (var tool in tools)
        {
            if (string.Equals(tool.DisplayName, providerName, StringComparison.Ordinal)
                || string.Equals(tool.ToolId, providerName, StringComparison.Ordinal)
                || string.Equals(SanitizeForProvider(tool.DisplayName), providerName, StringComparison.Ordinal))
            {
                return tool.ToolId;
            }
        }

        return providerName;
    }

    private static bool IsProviderSafe(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaximumNameLength)
        {
            return false;
        }

        foreach (var character in name)
        {
            if (!IsAsciiLetterOrDigit(character) && character is not '_' and not '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCallNameStyle(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var character in name)
        {
            if (IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or '/' or ':' or '@')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static string SanitizeForProvider(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        if (IsProviderSafe(name))
        {
            return name;
        }

        var builder = new StringBuilder(name.Length);
        var lastWasUnderscore = false;
        foreach (var character in name)
        {
            if (IsAsciiLetterOrDigit(character) || character is '-' or '_')
            {
                builder.Append(character);
                lastWasUnderscore = character == '_';
                continue;
            }

            if (character is '.' or '/' or ':' or '@' or ' ' or '+')
            {
                if (builder.Length == 0 || lastWasUnderscore)
                {
                    continue;
                }

                builder.Append('_');
                lastWasUnderscore = true;
            }
        }

        var result = builder.ToString().Trim('_');
        if (result.Length > MaximumNameLength)
        {
            result = result[..MaximumNameLength].TrimEnd('_');
        }

        return result;
    }

    private static string EncodeToolId(string toolId)
    {
        var builder = new StringBuilder(toolId.Length + 8);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in toolId.EnumerateRunes())
        {
            if (rune.IsAscii && IsAsciiLetterOrDigit((char)rune.Value))
            {
                builder.Append((char)rune.Value);
            }
            else if (rune.Value == '-')
            {
                builder.Append('-');
            }
            else if (rune.Value == '_')
            {
                builder.Append('_');
            }
            else if (rune.Value == '.')
            {
                builder.Append("__");
            }
            else
            {
                var byteCount = rune.EncodeToUtf8(bytes);
                for (var index = 0; index < byteCount; index++)
                {
                    builder.Append("_x");
                    builder.Append(bytes[index].ToString("X2", CultureInfo.InvariantCulture));
                }
            }
        }

        if (builder.Length <= MaximumNameLength)
        {
            return builder.ToString();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toolId)));
        const int hashLength = 12;
        var prefixLength = MaximumNameLength - hashLength - 2;
        return string.Concat(builder.ToString(0, prefixLength), "__", hash.AsSpan(0, hashLength));
    }

    private static bool IsAsciiLetterOrDigit(char character) =>
        character is >= 'A' and <= 'Z'
        or >= 'a' and <= 'z'
        or >= '0' and <= '9';
}
