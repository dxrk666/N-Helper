using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NHelper.Diagnostics;

/// <summary>
/// Removes local identifying data from the diagnostics bundle. The exporter is opt-in, but
/// users commonly attach the ZIP to a public issue, so the bundle must be safe by default.
/// </summary>
public static class DiagnosticsRedactor
{
    internal sealed record RedactionContext(
        string? UserProfile,
        string? UserName,
        string? MachineName,
        string? UserDomainName,
        string? DnsHostName = null)
    {
        public static RedactionContext FromEnvironment()
        {
            string? dnsHostName = null;
            try
            {
                dnsHostName = Dns.GetHostName();
            }
            catch
            {
                // DNS lookup can fail in sandboxed or offline states; MachineName still applies.
            }

            return new RedactionContext(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.UserName,
                Environment.MachineName,
                Environment.UserDomainName,
                dnsHostName);
        }
    }

    private const string SensitiveKeyList =
        "SerialNumber|BIOSSerialNumber|BaseBoardSerial|ChassisSerial|DiskSerial|" +
        "SystemUuid|GpuUuid|MachineGuid|AssetTag|UUID|" +
        "BiosPassword|SupervisorPassword|UserPassword|Password|Passphrase|Secret|ApiKey|AccessToken";

    private const string Ipv4Core = @"(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)";
    private const string Hextet = @"[0-9A-Fa-f]{1,4}";

    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SerialNumber",
        "BIOSSerialNumber",
        "BaseBoardSerial",
        "UUID",
        "SystemUuid",
        "AssetTag",
        "MachineGuid"
    };

    private static readonly string[] SensitiveKeySubstrings =
    {
        "serial",
        "uuid",
        "machineguid",
        "assettag",
        "password",
        "passphrase",
        "secret",
        "token",
        "apikey",
        "macaddress",
        "ipaddress",
        "hostname",
        "machinename",
        "username",
        "userdomain",
        "userprofile",
        "runasuser"
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Regex UserPathWithSubfolderPattern = new(
        @"[A-Za-z]:(?:\\{1,2}|/)Users(?:\\{1,2}|/)[^\\/\r\n""'<>|]+(?=(?:\\{1,2}|/))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UserPathFallbackPattern = new(
        @"[A-Za-z]:(?:\\{1,2}|/)Users(?:\\{1,2}|/)[^\\/\s""'<>|,;]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex StructuredIdentityHeaderPattern = new(
        @"^([ \t]*(?:HostName|Author|Run As User|Имя узла|Автор|Запуск от имени)[ \t]*:[ \t]*)([^\r\n]+?)[ \t]*(\r?)$",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static readonly Regex VolumeGuidPattern = new(
        @"((?:\\\\\\\\|\\\\)\?(?:\\\\|\\)Volume)\{[0-9A-Fa-f-]{36}\}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex GpuUuidPattern = new(
        @"GPU-[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SensitiveJsonKeyValuePattern = new(
        $@"(?i)(""({SensitiveKeyList})""[ \t]*:[ \t]*)""((?:[^""\\]|\\.)*)""",
        RegexOptions.Compiled);

    private static readonly Regex SensitiveTextKeyValuePattern = new(
        $@"(?i)\b((?:{SensitiveKeyList})[ \t]*[:=][ \t]*)([^\r\n,;}}\]]+)",
        RegexOptions.Compiled);

    private static readonly Regex SidPattern = new(
        @"\bS-1-5-21-\d+(?:-\d+){3,}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Ipv6Pattern = new(
        $@"(?<![0-9A-Fa-f:])(?:" +
        $@"(?:{Hextet}:){{6}}{Ipv4Core}|" +
        $@"(?:{Hextet}:){{1,5}}:{Ipv4Core}|" +
        $@"(?:{Hextet}:){{1,4}}:{Hextet}:{Ipv4Core}|" +
        $@"(?:{Hextet}:){{1,3}}(?::{Hextet}){{1,2}}:{Ipv4Core}|" +
        $@"(?:{Hextet}:){{1,2}}(?::{Hextet}){{1,3}}:{Ipv4Core}|" +
        $@"{Hextet}:(?::{Hextet}){{1,4}}:{Ipv4Core}|" +
        $@"::(?:{Hextet}:){{0,5}}{Ipv4Core}|" +
        $@"(?:{Hextet}:){{7}}{Hextet}|" +
        $@"(?:{Hextet}:){{1,6}}:{Hextet}|" +
        $@"(?:{Hextet}:){{1,5}}(?::{Hextet}){{2}}|" +
        $@"(?:{Hextet}:){{1,4}}(?::{Hextet}){{3}}|" +
        $@"(?:{Hextet}:){{1,3}}(?::{Hextet}){{4}}|" +
        $@"(?:{Hextet}:){{1,2}}(?::{Hextet}){{5}}|" +
        $@"{Hextet}:(?::{Hextet}){{6}}|" +
        $@"(?:{Hextet}:){{1,7}}:|" +
        $@"::{Hextet}(?::{Hextet}){{0,6}}" +
        $@")(?:%[0-9A-Za-z._-]+)?(?![0-9A-Fa-f:])",
        RegexOptions.Compiled);

    private static readonly Regex Ipv4Pattern = new(
        $@"\b{Ipv4Core}\b",
        RegexOptions.Compiled);

    private static readonly Regex MacAddressPattern = new(
        @"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b",
        RegexOptions.Compiled);

    private static readonly Regex EmailPattern = new(
        @"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Redact(string? text) => Redact(text, RedactionContext.FromEnvironment());

    internal static string Redact(string? text, RedactionContext context)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var result = text;

        // Replace explicit user profile paths (single, JSON-escaped, and forward-slash forms)
        // before domain\user rules so "C:\Users\name" never degrades into "C:\<domain>\<user>".
        result = RedactUserProfilePaths(result, context.UserProfile);
        result = UserPathWithSubfolderPattern.Replace(result, "%USERPROFILE%");
        result = UserPathFallbackPattern.Replace(result, "%USERPROFILE%");

        if (!string.IsNullOrWhiteSpace(context.UserDomainName) &&
            !string.IsNullOrWhiteSpace(context.UserName))
        {
            var exactDomainUserPattern =
                $@"(?<![A-Za-z0-9_]){Regex.Escape(context.UserDomainName)}\\{{1,2}}{Regex.Escape(context.UserName)}(?![A-Za-z0-9])";
            result = Regex.Replace(result, exactDomainUserPattern, @"<domain>\<user>", RegexOptions.IgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(context.UserName))
        {
            var generalDomainUserPattern =
                $@"(?<![A-Za-z0-9_])[^\s\\/:""']+\\{{1,2}}{Regex.Escape(context.UserName)}(?![A-Za-z0-9])";
            result = Regex.Replace(result, generalDomainUserPattern, @"<domain>\<user>", RegexOptions.IgnoreCase);
        }

        result = StructuredIdentityHeaderPattern.Replace(result, static match =>
        {
            var rawValue = match.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(rawValue) ||
                string.Equals(rawValue, "<redacted>", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            return match.Groups[1].Value + "<redacted>" + match.Groups[3].Value;
        });

        result = VolumeGuidPattern.Replace(result, "$1{<redacted>}");
        result = GpuUuidPattern.Replace(result, "GPU-<redacted>");

        result = SensitiveJsonKeyValuePattern.Replace(result, static match =>
        {
            var rawValue = match.Groups[3].Value;
            if (string.IsNullOrEmpty(rawValue) ||
                string.Equals(rawValue, "<redacted>", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rawValue, @"\u003Credacted\u003E", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            return match.Groups[1].Value + "\"<redacted>\"";
        });

        result = SensitiveTextKeyValuePattern.Replace(result, static match =>
        {
            var rawValue = match.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(rawValue) ||
                string.Equals(rawValue, "<redacted>", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rawValue, "GPU-<redacted>", StringComparison.OrdinalIgnoreCase) ||
                rawValue is "\"\"" or "''")
            {
                return match.Value;
            }

            return match.Groups[1].Value + "<redacted>";
        });

        // Emails run before standalone username/hostname tokens so "user@host.com" is redacted
        // as a complete email rather than "<user>@<host>.com".
        result = EmailPattern.Replace(result, "<email>");
        result = SidPattern.Replace(result, "<sid>");
        // IPv6 runs before IPv4 so IPv4-mapped addresses (::ffff:192.0.2.128) become <ipv6>.
        result = Ipv6Pattern.Replace(result, "<ipv6>");
        result = Ipv4Pattern.Replace(result, "<ip>");
        result = MacAddressPattern.Replace(result, "<mac>");

        result = RedactIdentityTokens(result, context);

        return result;
    }

    /// <summary>Recursively redacts string values before they are serialized to JSON.</summary>
    public static object? RedactObject(object? value) =>
        RedactObject(value, RedactionContext.FromEnvironment());

    internal static object? RedactObject(object? value, RedactionContext context)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return Redact(text, context);
            case JsonNode jsonNode:
                return RedactJsonNode(jsonNode, context);
            case JsonElement jsonElement:
                return RedactJsonElement(jsonElement, context);
            case IDictionary<string, object?> dictionary:
            {
                var redacted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in dictionary)
                {
                    redacted[RedactKey(pair.Key, context)] =
                        RedactDictionaryValue(pair.Key, pair.Value, context);
                }

                return redacted;
            }
            case IDictionary dictionary:
            {
                var redacted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (DictionaryEntry entry in dictionary)
                {
                    var key = entry.Key?.ToString() ?? string.Empty;
                    redacted[RedactKey(key, context)] =
                        RedactDictionaryValue(key, entry.Value, context);
                }

                return redacted;
            }
            case IEnumerable enumerable when TryRedactGenericDictionary(enumerable, context, out var genericDict):
                return genericDict;
            case IEnumerable enumerable:
            {
                var list = new List<object?>();
                foreach (var item in enumerable)
                {
                    list.Add(RedactObject(item, context));
                }

                return list;
            }
            default:
            {
                if (IsSimpleValue(value))
                {
                    return value;
                }

                try
                {
                    var node = JsonSerializer.SerializeToNode(value);
                    return RedactObject(node, context);
                }
                catch
                {
                    return Redact(value.ToString(), context);
                }
            }
        }
    }

    internal static string RedactJsonText(string? jsonText, RedactionContext? context = null)
    {
        if (string.IsNullOrEmpty(jsonText)) return jsonText ?? string.Empty;

        var ctx = context ?? RedactionContext.FromEnvironment();
        try
        {
            var node = JsonNode.Parse(jsonText);
            if (node is null)
            {
                return Redact(jsonText, ctx);
            }

            var redacted = RedactObject(node, ctx);
            var serialized = JsonSerializer.Serialize(redacted, IndentedJsonOptions);
            return Redact(serialized, ctx);
        }
        catch (JsonException)
        {
            return Redact(jsonText, ctx);
        }
    }

    private static string RedactUserProfilePaths(string text, string? userProfile)
    {
        if (string.IsNullOrWhiteSpace(userProfile)) return text;

        var trimmed = userProfile.TrimEnd('\\', '/');
        if (trimmed.Length <= 2 || (!trimmed.Contains('\\') && !trimmed.Contains('/')))
        {
            return text;
        }

        var singleSlash = trimmed.Replace('/', '\\');
        var doubleSlash = singleSlash.Replace("\\", "\\\\");
        var forwardSlash = singleSlash.Replace('\\', '/');

        var result = text;
        foreach (var variant in new[] { doubleSlash, singleSlash, forwardSlash })
        {
            var pattern = Regex.Escape(variant) + @"(?=$|[\\/\s""'<>|,;\)\]\}])";
            result = Regex.Replace(result, pattern, "%USERPROFILE%", RegexOptions.IgnoreCase);
        }

        return result;
    }

    private static string RedactIdentityTokens(string text, RedactionContext context)
    {
        var tokens = new List<(string Token, string Replacement, int Priority)>();

        void AddToken(string? token, string replacement, int priority)
        {
            if (string.IsNullOrWhiteSpace(token)) return;
            if (tokens.Any(existing => string.Equals(existing.Token, token, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            tokens.Add((token, replacement, priority));
        }

        AddToken(context.MachineName, "<host>", 0);
        AddToken(context.DnsHostName, "<host>", 0);
        AddToken(context.UserDomainName, "<domain>", 1);
        AddToken(context.UserName, "<user>", 2);

        var result = text;
        foreach (var (token, replacement, _) in tokens
                     .OrderByDescending(entry => entry.Token.Length)
                     .ThenBy(entry => entry.Priority))
        {
            var escaped = Regex.Escape(token);
            var pattern = token.Length >= 2
                ? $@"(?<![A-Za-z0-9]){escaped}(?![A-Za-z0-9])"
                : $@"\b{escaped}\b";
            result = Regex.Replace(result, pattern, replacement, RegexOptions.IgnoreCase);
        }

        return result;
    }

    private static object? RedactJsonNode(JsonNode node, RedactionContext context)
    {
        switch (node)
        {
            case JsonObject jsonObject:
            {
                var redacted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in jsonObject)
                {
                    redacted[RedactKey(pair.Key, context)] =
                        RedactDictionaryValue(pair.Key, pair.Value, context);
                }

                return redacted;
            }
            case JsonArray jsonArray:
            {
                var list = new List<object?>(jsonArray.Count);
                foreach (var item in jsonArray)
                {
                    list.Add(RedactObject(item, context));
                }

                return list;
            }
            case JsonValue jsonValue:
            {
                if (jsonValue.TryGetValue<string>(out var str))
                {
                    return Redact(str, context);
                }

                if (jsonValue.TryGetValue<JsonElement>(out var elem))
                {
                    return RedactJsonElement(elem, context);
                }

                return jsonValue.GetValueKind() switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => Redact(jsonValue.ToString(), context),
                    JsonValueKind.Number => ExtractNumber(jsonValue),
                    _ => jsonValue
                };
            }
            default:
                return null;
        }
    }

    private static object? ExtractNumber(JsonValue jsonValue)
    {
        if (jsonValue.TryGetValue<long>(out var i64)) return i64;
        if (jsonValue.TryGetValue<ulong>(out var u64)) return u64;
        if (jsonValue.TryGetValue<decimal>(out var dec)) return dec;
        if (jsonValue.TryGetValue<double>(out var dbl)) return dbl;
        return jsonValue;
    }

    private static object? RedactJsonElement(JsonElement element, RedactionContext context)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var redacted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in element.EnumerateObject())
                {
                    redacted[RedactKey(prop.Name, context)] =
                        RedactDictionaryValue(prop.Name, prop.Value, context);
                }

                return redacted;
            }
            case JsonValueKind.Array:
            {
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(RedactJsonElement(item, context));
                }

                return list;
            }
            case JsonValueKind.String:
                return Redact(element.GetString(), context);
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var i64)) return i64;
                if (element.TryGetUInt64(out var u64)) return u64;
                if (element.TryGetDecimal(out var dec)) return dec;
                if (element.TryGetDouble(out var dbl)) return dbl;
                return element;
            default:
                return element;
        }
    }

    private static bool TryRedactGenericDictionary(
        IEnumerable enumerable,
        RedactionContext context,
        out Dictionary<string, object?>? redacted)
    {
        var type = enumerable.GetType();
        var isDictionary = type.GetInterfaces().Any(iface =>
            iface.IsGenericType &&
            (iface.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>) ||
             iface.GetGenericTypeDefinition() == typeof(IDictionary<,>)));

        if (!isDictionary)
        {
            redacted = null;
            return false;
        }

        redacted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in enumerable)
        {
            if (entry is null) continue;
            var entryType = entry.GetType();
            var rawKey = entryType.GetProperty("Key")?.GetValue(entry)?.ToString() ?? string.Empty;
            var rawValue = entryType.GetProperty("Value")?.GetValue(entry);
            redacted[RedactKey(rawKey, context)] = RedactDictionaryValue(rawKey, rawValue, context);
        }

        return true;
    }

    private static bool IsSimpleValue(object value)
    {
        var type = value.GetType();
        return type.IsPrimitive ||
               type.IsEnum ||
               value is decimal or DateTime or DateTimeOffset or TimeSpan or Guid;
    }

    private static string RedactKey(string key, RedactionContext context)
    {
        var redacted = Redact(key, context);
        return string.Equals(redacted, key, StringComparison.Ordinal) ? key : redacted;
    }

    private static object? RedactDictionaryValue(string key, object? value, RedactionContext context)
    {
        if (IsSensitiveKey(key) && !IsNullOrEmptyValue(value))
        {
            return "<redacted>";
        }

        return RedactObject(value, context);
    }

    private static bool IsNullOrEmptyValue(object? value) => value switch
    {
        null => true,
        string text => text.Length == 0,
        JsonElement element => element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                               (element.ValueKind == JsonValueKind.String && element.GetString()?.Length == 0),
        JsonValue jsonValue => jsonValue.GetValueKind() is JsonValueKind.Null or JsonValueKind.Undefined ||
                               (jsonValue.TryGetValue<string>(out var s) && s.Length == 0),
        _ => false
    };

    private static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (key.Equals("Password on Boot", StringComparison.OrdinalIgnoreCase)) return false;
        if (SensitiveKeys.Contains(key)) return true;

        var normalized = new string(key.Where(ch => ch is not (' ' or '_' or '-')).ToArray());
        foreach (var token in SensitiveKeySubstrings)
        {
            if (key.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
