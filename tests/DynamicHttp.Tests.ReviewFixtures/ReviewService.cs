using System.ComponentModel.DataAnnotations;

namespace DynamicHttp.Tests.ReviewFixtures;

// Lives in its own assembly so that tests scanning the main test assembly do not map it.
[HttpService("review")]
public sealed class ReviewService
{
    public const string HeaderScheme = "Header";

    [HttpGet("secure"), DynamicAuthorize(Policy = "counted")]
    public string Secure() => "ok";

    [HttpPost("cookie"), DynamicAuthorize(AuthenticationSchemes = HeaderScheme + ",Cookies")]
    public string Cookie() => "ok";

    [HttpPost("body")]
    public string Body(ReviewDto dto) => "ok";

    [HttpGet("date")]
    public DateTime Date([FromQuery] DateTime value) => value;

    [HttpGet("parse")]
    public string Parse([FromQuery] DateOnly day, [FromQuery] ReviewCode code) => $"{day:yyyy-MM-dd}|{code.Value}";

    [HttpGet("parse-null")]
    public string ParseNull([FromQuery] NullParsingCode code) => code is null ? "null" : "value";

    [HttpGet("parse-null-optional")]
    public string ParseNullOptional([FromQuery] NullParsingCode? code) => code is null ? "null" : "value";

    [HttpGet("long-error")]
    public string LongError([FromQuery, LongMessage] string? value) => value ?? "empty";

    [HttpPost("nullable-body")]
    public string NullableBody([FromBody] string? value) => value ?? "null";

    [HttpGet("collection")]
    public string Collection([FromQuery] int[] ids) => string.Join(",", ids);

    [HttpGet("page/{page=10}")]
    public int Page([FromRoute] int page) => page;

    [HttpPost("item/{id}")]
    public string Item([FromRoute] int id, [FromQuery] string? q, ReviewDto dto) => "ok";
}

public sealed record ReviewDto([property: Required] string? Name);

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class LongMessageAttribute : ValidationAttribute
{
    public override bool IsValid(object? value) => value is not "bad";

    public override string FormatErrorMessage(string name) => new('x', 5000);
}

public sealed class NullParsingCode : IParsable<NullParsingCode>
{
    public static NullParsingCode Parse(string s, IFormatProvider? provider) => new();

    public static bool TryParse(string? s, IFormatProvider? provider, out NullParsingCode result)
    {
        result = null!;
        return true;
    }
}

public readonly record struct ReviewCode(int Value) : IParsable<ReviewCode>
{
    public static ReviewCode Parse(string s, IFormatProvider? provider) => new(int.Parse(s, provider));

    public static bool TryParse(string? s, IFormatProvider? provider, out ReviewCode result)
    {
        bool parsed = int.TryParse(s, provider, out int value);
        result = new(value);
        return parsed;
    }
}
