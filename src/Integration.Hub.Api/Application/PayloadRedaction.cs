// ---------------------------------------------------------------------------
// Redaction of outbound payloads before they are written to the evidence trail.
//
// DeliveryAttempt is append-only and retained for seven years. That is exactly
// what makes it useful, and exactly why it must not hold a vendor API key or an
// employee's National Insurance number: there is no code path that can go back
// and remove one, by design.
//
// So anything that lands in the attempt record is redacted first. This is the
// .NET counterpart of the Python service's app/core/redaction.py and applies the
// same rule -- mask stably, so two records about the same employee can still be
// correlated without the identifier ever being stored.
//
// Over-masking is the deliberate failure direction. A support engineer losing a
// field they wanted is recoverable; a credential in a seven-year record is not.
// ---------------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Integration.Hub.Api.Application;

public static partial class PayloadRedaction
{
    public const string Redacted = "[redacted]";

    /// <summary>Depth cap, so a pathological payload cannot stall a delivery.</summary>
    private const int MaxDepth = 12;

    /// <summary>
    /// Property names whose value is dropped wholesale, whatever it contains.
    /// Matched case-insensitively and ignoring underscores and hyphens, because
    /// vendors disagree about casing and we do not control their schemas.
    /// </summary>
    private static readonly HashSet<string> SensitiveKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "accesstoken",
            "accountnumber",
            "apikey",
            "authorization",
            "bankaccount",
            "clientsecret",
            "credential",
            "dateofbirth",
            "email",
            "nationalinsurancenumber",
            "nino",
            "password",
            "privatekey",
            "refreshtoken",
            "secret",
            "signature",
            "sortcode",
            "token",
        };

    [GeneratedRegex(@"\b([A-Z]{2})\s?\d{2}\s?\d{2}\s?\d{2}\s?([A-D])\b", RegexOptions.IgnoreCase)]
    private static partial Regex NinoPattern();

    [GeneratedRegex(@"\b[\w.+-]+@[\w-]+\.[\w.-]+\b")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\b\d{2}-\d{2}-\d{2}\b")]
    private static partial Regex SortCodePattern();

    [GeneratedRegex(@"\b\d{8}\b")]
    private static partial Regex AccountNumberPattern();

    /// <summary>Normalise a property name so casing and separators do not matter.</summary>
    private static string Normalise(string key) =>
        key.Replace("_", string.Empty, StringComparison.Ordinal)
           .Replace("-", string.Empty, StringComparison.Ordinal);

    public static bool IsSensitiveKey(string key) => SensitiveKeys.Contains(Normalise(key));

    /// <summary>Apply every pattern mask to a free-text value.</summary>
    public static string RedactText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var masked = NinoPattern().Replace(
            value, m => $"{m.Groups[1].Value.ToUpperInvariant()}******{m.Groups[2].Value.ToUpperInvariant()}");

        masked = EmailPattern().Replace(masked, m =>
        {
            var at = m.Value.IndexOf('@', StringComparison.Ordinal);
            var local = m.Value[..at];
            var domain = m.Value[(at + 1)..];
            return local.Length > 0 ? $"{local[0]}***@{domain}" : $"***@{domain}";
        });

        masked = SortCodePattern().Replace(masked, "**-**-**");
        return AccountNumberPattern().Replace(masked, "********");
    }

    /// <summary>
    /// Redact a JSON payload, returning JSON. A payload that will not parse is
    /// not passed through -- it is replaced entirely, because we cannot reason
    /// about what is in something we could not read.
    /// </summary>
    public static string RedactJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{}";
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return $"{{\"{Redacted}\":\"unparseable payload\"}}";
        }

        var redacted = RedactNode(node, 0);
        return redacted?.ToJsonString() ?? "null";
    }

    private static JsonNode? RedactNode(JsonNode? node, int depth)
    {
        if (node is null)
        {
            return null;
        }

        if (depth >= MaxDepth)
        {
            return JsonValue.Create(Redacted);
        }

        switch (node)
        {
            case JsonObject obj:
            {
                var result = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    result[key] = IsSensitiveKey(key)
                        ? JsonValue.Create(Redacted)
                        : RedactNode(value?.DeepClone(), depth + 1);
                }

                return result;
            }

            case JsonArray array:
            {
                var result = new JsonArray();
                foreach (var item in array)
                {
                    result.Add(RedactNode(item?.DeepClone(), depth + 1));
                }

                return result;
            }

            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(RedactText(text));

            default:
                return node.DeepClone();
        }
    }

    /// <summary>
    /// Redact outbound HTTP headers. Whole values are dropped for sensitive
    /// header names rather than pattern-masked -- a bearer token has no
    /// structure worth preserving.
    /// </summary>
    public static IReadOnlyDictionary<string, string> RedactHeaders(
        IEnumerable<KeyValuePair<string, string>> headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            result[name] = IsSensitiveHeader(name) ? Redacted : RedactText(value);
        }

        return result;
    }

    /// <summary>
    /// Header names carry an <c>X-</c> prefix by convention -- X-Signature,
    /// X-Api-Key, X-Auth-Token -- so the prefix is stripped before matching.
    /// Applied only to headers, not to JSON properties, because the convention
    /// is a header one and stripping it elsewhere would over-match.
    /// </summary>
    public static bool IsSensitiveHeader(string name)
    {
        if (IsSensitiveKey(name))
        {
            return true;
        }

        var normalised = Normalise(name);
        return normalised.StartsWith('x')
               && SensitiveKeys.Contains(normalised[1..]);
    }
}
