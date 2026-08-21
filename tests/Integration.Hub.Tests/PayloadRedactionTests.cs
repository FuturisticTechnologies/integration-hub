using System.Text.Json.Nodes;
using Integration.Hub.Api.Application;
using Xunit;

namespace Integration.Hub.Tests;

public class PayloadRedactionTests
{
    // --------------------------------------------------------------- text

    [Fact]
    public void NinoKeepsOnlyItsPrefixAndSuffix()
    {
        Assert.Equal("QQ******C", PayloadRedaction.RedactText("QQ123456C"));
    }

    [Fact]
    public void SpacedNinoIsAlsoMatched()
    {
        Assert.Equal("QQ******C", PayloadRedaction.RedactText("QQ 12 34 56 C"));
    }

    [Fact]
    public void EmailKeepsItsDomainForTriage()
    {
        Assert.Equal(
            "p***@example.co.uk",
            PayloadRedaction.RedactText("payroll@example.co.uk"));
    }

    [Fact]
    public void SortCodeAndAccountNumberAreMasked()
    {
        Assert.Equal(
            "sort **-**-** acct ********",
            PayloadRedaction.RedactText("sort 20-30-40 acct 12345678"));
    }

    [Fact]
    public void OrdinaryTextIsLeftAlone()
    {
        Assert.Equal("pay run committed", PayloadRedaction.RedactText("pay run committed"));
    }

    [Fact]
    public void EmptyTextIsHandled()
    {
        Assert.Equal(string.Empty, PayloadRedaction.RedactText(string.Empty));
    }

    // ---------------------------------------------------------------- keys

    [Theory]
    [InlineData("password")]
    [InlineData("Password")]
    [InlineData("client_secret")]
    [InlineData("Client-Secret")]
    [InlineData("apiKey")]
    [InlineData("national_insurance_number")]
    [InlineData("accessToken")]
    public void SensitiveKeysAreRecognisedRegardlessOfStyle(string key)
    {
        Assert.True(PayloadRedaction.IsSensitiveKey(key));
    }

    [Theory]
    [InlineData("employee_number")]
    [InlineData("gross_pay")]
    [InlineData("tenant_id")]
    public void OrdinaryKeysAreNotSensitive(string key)
    {
        Assert.False(PayloadRedaction.IsSensitiveKey(key));
    }

    // ---------------------------------------------------------------- json

    [Fact]
    public void SensitivePropertiesAreDroppedWholesale()
    {
        var result = PayloadRedaction.RedactJson(
            """{"client_secret":"super-secret-value","vendor":"Xero"}""");

        var node = JsonNode.Parse(result)!;
        Assert.Equal(PayloadRedaction.Redacted, (string?)node["client_secret"]);
        Assert.Equal("Xero", (string?)node["vendor"]);
    }

    [Fact]
    public void IdentifiersInsideOrdinaryFieldsAreStillMasked()
    {
        var result = PayloadRedaction.RedactJson(
            """{"note":"employee QQ123456C queried their payslip"}""");

        Assert.DoesNotContain("QQ123456C", result, StringComparison.Ordinal);
        Assert.Contains("QQ******C", result, StringComparison.Ordinal);
    }

    [Fact]
    public void NestedObjectsAreWalked()
    {
        var result = PayloadRedaction.RedactJson(
            """{"employee":{"detail":{"nino":"QQ123456C","name":"Sam"}}}""");

        var node = JsonNode.Parse(result)!;
        Assert.Equal(PayloadRedaction.Redacted, (string?)node["employee"]!["detail"]!["nino"]);
        Assert.Equal("Sam", (string?)node["employee"]!["detail"]!["name"]);
    }

    [Fact]
    public void ArraysAreWalked()
    {
        var result = PayloadRedaction.RedactJson(
            """{"lines":[{"email":"a@b.com"},{"note":"20-30-40"}]}""");

        var node = JsonNode.Parse(result)!;
        Assert.Equal(PayloadRedaction.Redacted, (string?)node["lines"]![0]!["email"]);
        Assert.Equal("**-**-**", (string?)node["lines"]![1]!["note"]);
    }

    [Fact]
    public void NumbersAndBooleansSurviveUnchanged()
    {
        var result = PayloadRedaction.RedactJson(
            """{"gross_pay":4200.50,"committed":true,"employee_count":3}""");

        var node = JsonNode.Parse(result)!;
        Assert.Equal(4200.50m, (decimal?)node["gross_pay"]);
        Assert.True((bool?)node["committed"]);
        Assert.Equal(3, (int?)node["employee_count"]);
    }

    [Fact]
    public void NullsSurvive()
    {
        var result = PayloadRedaction.RedactJson("""{"delivered_at":null}""");
        var node = JsonNode.Parse(result)!;
        Assert.Null(node["delivered_at"]);
    }

    [Fact]
    public void UnparseablePayloadIsReplacedNotPassedThrough()
    {
        // We cannot reason about what is inside something we could not read,
        // so none of it reaches a seven-year record.
        var result = PayloadRedaction.RedactJson("{not json at all");

        Assert.DoesNotContain("not json at all", result, StringComparison.Ordinal);
        Assert.Contains(PayloadRedaction.Redacted, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankPayloadBecomesAnEmptyObject(string? payload)
    {
        Assert.Equal("{}", PayloadRedaction.RedactJson(payload));
    }

    [Fact]
    public void DeepNestingTerminatesWithoutThrowing()
    {
        var json = new string('[', 40) + "\"QQ123456C\"" + new string(']', 40);
        var result = PayloadRedaction.RedactJson(json);

        Assert.DoesNotContain("QQ123456C", result, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------- headers

    [Fact]
    public void AuthorizationHeaderIsDroppedEntirely()
    {
        var result = PayloadRedaction.RedactHeaders(new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer abcdef123456",
            ["Content-Type"] = "application/json",
        });

        Assert.Equal(PayloadRedaction.Redacted, result["Authorization"]);
        Assert.Equal("application/json", result["Content-Type"]);
    }

    [Fact]
    public void HeaderLookupIsCaseInsensitive()
    {
        var result = PayloadRedaction.RedactHeaders(new Dictionary<string, string>
        {
            ["x-signature"] = "deadbeef",
        });

        Assert.Equal(PayloadRedaction.Redacted, result["X-Signature"]);
    }

    [Fact]
    public void OrdinaryHeaderValuesAreStillPatternMasked()
    {
        var result = PayloadRedaction.RedactHeaders(new Dictionary<string, string>
        {
            ["X-Reference"] = "ref QQ123456C",
        });

        Assert.Equal("ref QQ******C", result["X-Reference"]);
    }
}
