using System.Text;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite;

/// <summary>
/// 把 Runtime 工具名映射为模型可接受的函数名，并在响应中还原为工具 ID。
/// 合法的 DisplayName 直接使用，否则压成安全短名，仍不合法时编码 ToolId。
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

        var sanitized = Sanitize(displayName);
        if (IsProviderSafe(sanitized))
        {
            return sanitized;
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
                || string.Equals(Sanitize(tool.DisplayName), providerName, StringComparison.Ordinal))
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
            if (!char.IsAsciiLetterOrDigit(character) && character is not '_' and not '-')
            {
                return false;
            }
        }

        return true;
    }

    private static string Sanitize(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(name.Length);
        var lastWasUnderscore = false;
        foreach (var character in name)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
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
        return result.Length > MaximumNameLength ? result[..MaximumNameLength].TrimEnd('_') : result;
    }

    private static string EncodeToolId(string toolId)
    {
        var builder = new StringBuilder(toolId.Length + 8);
        foreach (var character in toolId)
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (character == '-')
            {
                builder.Append("__");
            }
            else
            {
                builder.Append('u').Append(((int)character).ToString("X4"));
            }
        }

        return builder.ToString();
    }
}
