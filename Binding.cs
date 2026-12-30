using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace DynamicHttp;

internal static class DynamicHttpBinding
{
    private const int MaxReportedErrors = 10;
    private const int MaxReportedErrorLength = 1024;
    public static async ValueTask<object?> BindAsync(HttpContext context, ParameterDefinition definition)
    {
        return definition.Kind switch
        {
            BindingKind.CancellationToken => context.RequestAborted,
            BindingKind.Services => context.RequestServices.GetRequiredService(definition.ParameterType),
            BindingKind.HttpContext => context,
            BindingKind.HttpRequest => context.Request,
            BindingKind.HttpResponse => context.Response,
            BindingKind.User => context.User,
            BindingKind.Route => ConvertValue(context.Request.RouteValues[definition.Name], definition),
            BindingKind.Query => BindValues(context.Request.Query[definition.Name], definition),
            BindingKind.Header => BindValues(context.Request.Headers[definition.Name], definition),
            BindingKind.Body => await BindBodyAsync(context, definition),
            _ => throw new ArgumentOutOfRangeException(nameof(definition.Kind))
        };
    }

    /// <summary>
    /// Applies DataAnnotations validation to a bound argument when
    /// <see cref="DynamicHttpOptions.ValidateModels"/> is enabled. Parameter attributes and object
    /// validation share the same switch. Error messages never include the raw request value.
    /// </summary>
    public static void Validate(object? value, ParameterDefinition definition,
        IServiceProvider services, bool validateModels)
    {
        if (!validateModels)
        {
            return;
        }

        if (definition.ValidationAttributes.Count > 0)
        {
            // ValidationContext requires a non-null instance even when validating a null value.
            var context = new ValidationContext(value ?? new object(), services, items: null)
            {
                MemberName = definition.Name
            };
            var results = new List<ValidationResult>();

            if (!Validator.TryValidateValue(value, context, results, definition.ValidationAttributes))
            {
                throw new ValidationHttpException(FormatErrors(definition.Name, results),
                    ToErrors(definition.Name, results));
            }
        }

        if (!definition.RequiresObjectValidation || value is null)
        {
            return;
        }

        IReadOnlyList<ValidationResult> objectResults =
            DynamicHttpValidation.Validate(value, services, out bool truncated);

        if (objectResults.Count > 0)
        {
            throw new ValidationHttpException(FormatErrors(definition.Name, objectResults, truncated),
                ToErrors(definition.Name, objectResults));
        }
    }

    private static Dictionary<string, string[]> ToErrors(string parameterName,
        IEnumerable<ValidationResult> results) =>
        results
            .Where(result => !string.IsNullOrWhiteSpace(result.ErrorMessage))
            .Take(MaxReportedErrors)
            .GroupBy(result => result.MemberNames
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? parameterName)
            .ToDictionary(group => group.Key, group => group
                .Select(result => TruncateErrorMessage(result.ErrorMessage!))
                .ToArray());

    private static string TruncateErrorMessage(string message) =>
        message.Length <= MaxReportedErrorLength
            ? message
            : message[..MaxReportedErrorLength] + "…";

    private static string FormatErrors(string parameterName, IEnumerable<ValidationResult> results,
        bool truncated = false)
    {
        string[] all = results
            .Where(result => !string.IsNullOrWhiteSpace(result.ErrorMessage))
            .Select(result =>
            {
                string? member = result.MemberNames
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));

                return string.IsNullOrEmpty(member)
                    ? result.ErrorMessage!
                    : $"{member}: {result.ErrorMessage}";
            })
            .ToArray();

        string messages = string.Join("; ", all.Take(MaxReportedErrors));

        if (messages.Length == 0)
        {
            return $"Parameter '{parameterName}' is not valid.";
        }

        if (messages.Length > MaxReportedErrorLength)
        {
            messages = messages[..MaxReportedErrorLength] + "…";
        }

        if (all.Length > MaxReportedErrors || truncated)
        {
            messages += " (additional errors omitted)";
        }

        return $"Parameter '{parameterName}' is not valid: {messages}";
    }

    private static async ValueTask<object?> BindBodyAsync(HttpContext context, ParameterDefinition definition)
    {
        if (!context.Request.HasJsonContentType())
        {
            throw new BadRequestHttpException($"Parameter '{definition.Name}' requires a 'application/json' request body.");
        }

        if (context.Request.ContentLength is 0)
        {
            throw new BadRequestHttpException($"Parameter '{definition.Name}' requires a non-empty request body.");
        }

        // ReadFromJsonAsync throws InvalidOperationException (a 500) for an unknown charset.
        // Check it here rather than catching that type, which would also hide converter bugs.
        if (MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType) &&
            mediaType.Charset.HasValue && !IsKnownCharset(HeaderUtilities.RemoveQuotes(mediaType.Charset).ToString()))
        {
            throw new BadRequestHttpException($"Parameter '{definition.Name}' uses an unsupported request charset.");
        }

        object? body;

        try
        {
            body = await context.Request.ReadFromJsonAsync(definition.ParameterType, context.RequestAborted);
        }
        catch (JsonException)
        {
            throw new BadRequestHttpException($"Parameter '{definition.Name}' could not be deserialized: the request body is not valid JSON.");
        }
        catch (NotSupportedException exception)
        {
            throw new BadRequestHttpException(
                $"Parameter '{definition.Name}' cannot be bound from an 'application/json' request body.", exception);
        }

        // A JSON null is only valid for nullable parameters. An absent/empty body is rejected
        // above (or surfaces as a JsonException for chunked requests).
        if (body is null && !definition.IsNullable)
        {
            throw new BadRequestHttpException($"Parameter '{definition.Name}' requires a non-null JSON value.");
        }

        return body;
    }

    /// <summary>
    /// Binds a query/header value source. Array and collection parameters receive every value
    /// (for example <c>?ids=1&amp;ids=2</c>); scalar parameters keep the first value, which is the
    /// behavior of previous versions.
    /// </summary>
    private static object? BindValues(StringValues values, ParameterDefinition definition)
    {
        if (!TryGetCollectionElementType(definition.ParameterType, out Type elementType))
        {
            return ConvertValue(values.FirstOrDefault(), definition);
        }

        if (values.Count == 0 && (definition.Parameter.HasDefaultValue || definition.IsNullable))
        {
            // No values were supplied. Honor the declared default/nullability instead of
            // fabricating an empty collection; a non-nullable collection still binds empty.
            return ConvertValue(null, definition);
        }

        ParameterDefinition elementDefinition = definition with
        {
            ParameterType = elementType,
            IsNullable = definition.IsElementNullable
        };

        List<object?> items = [];

        foreach (string? value in values)
        {
            items.Add(ConvertValue(value, elementDefinition));
        }

        if (definition.ParameterType.IsArray)
        {
            Array array = Array.CreateInstance(elementType, items.Count);

            for (int i = 0; i < items.Count; i++)
            {
                array.SetValue(items[i], i);
            }

            return array;
        }

        Type listType = typeof(List<>).MakeGenericType(elementType);
        IList list = (IList)Activator.CreateInstance(listType)!;

        foreach (object? item in items)
        {
            list.Add(item);
        }

        return list;
    }

    /// <summary>
    /// Detects array and collection targets that <see cref="List{T}"/> can satisfy. Types that
    /// only implement <see cref="IEnumerable{T}"/> through a different concrete collection (for
    /// example <c>HashSet&lt;T&gt;</c>) are not bound as collections and fall back to the scalar
    /// path, which reports a 400 instead of failing later at invocation time.
    /// </summary>
    internal static bool TryGetCollectionElementType(Type type, out Type elementType)
    {
        if (type == typeof(string))
        {
            elementType = type;

            return false;
        }

        if (type.IsArray)
        {
            elementType = type.GetElementType()!;

            return true;
        }

        Type[] interfaces = type.IsInterface
            ? [type, .. type.GetInterfaces()]
            : type.GetInterfaces();

        foreach (Type candidate in interfaces)
        {
            if (candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                Type candidateElement = candidate.GetGenericArguments()[0];
                Type listType = typeof(List<>).MakeGenericType(candidateElement);

                if (type.IsAssignableFrom(listType))
                {
                    elementType = candidateElement;

                    return true;
                }

                break;
            }
        }

        elementType = type;

        return false;
    }

    private static bool IsKnownCharset(string charset)
    {
        try
        {
            _ = Encoding.GetEncoding(charset);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private delegate bool Parser(string value, out object? result);

    private static readonly ConcurrentDictionary<Type, Parser?> Parsers = new();

    // Types Convert.ChangeType cannot produce (DateOnly, TimeSpan, Half, custom IParsable<T>).
    private static Parser? GetParser(Type type) => Parsers.GetOrAdd(type, static target =>
    {
        if (typeof(IConvertible).IsAssignableFrom(target) ||
            !target.GetInterfaces().Any(i => i.IsGenericType &&
                i.GetGenericTypeDefinition() == typeof(IParsable<>) &&
                i.GenericTypeArguments[0] == target))
        {
            return null;
        }

        return (Parser)typeof(DynamicHttpBinding)
            .GetMethod(nameof(CreateParser), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(target)
            .Invoke(null, null)!;
    });

    private static Parser CreateParser<T>() where T : IParsable<T> =>
        static (string value, out object? result) =>
        {
            bool parsed = T.TryParse(value, CultureInfo.InvariantCulture, out T? typed);
            result = typed;
            return parsed;
        };

    private static object? ConvertValue(object? value, ParameterDefinition definition)
    {
        Type type = definition.ParameterType;

        // An explicitly empty query/header value (for example "?page=") is treated as absent for
        // nullable value types, matching the usual minimal-API behavior.
        if (value is string { Length: 0 } && Nullable.GetUnderlyingType(type) is not null)
        {
            value = null;
        }

        if (value is null)
        {
            if (definition.Parameter.HasDefaultValue && definition.Parameter.DefaultValue is not DBNull)
            {
                // A declared default is honored for every binding kind: non-nullable value
                // types, nullable value types and reference types alike. Reflection reports
                // the default of many non-primitive value types (DateTime, Guid, custom
                // structs) as null, so materialize the zero value instead of passing null to
                // the compiled invoker.
                object? declaredDefault = definition.Parameter.DefaultValue;

                if (declaredDefault is null &&
                    definition.ParameterType.IsValueType &&
                    Nullable.GetUnderlyingType(definition.ParameterType) is null)
                {
                    return Activator.CreateInstance(definition.ParameterType);
                }

                return declaredDefault;
            }

            if (!definition.IsNullable)
            {
                throw new BadRequestHttpException($"A value for parameter '{definition.Name}' is required.");
            }

            return null;
        }

        var target = Nullable.GetUnderlyingType(type) ?? type;

        if (target.IsInstanceOfType(value))
        {
            return value;
        }

        // Convert.ChangeType would turn "...Z" into server-local time.
        if (target == typeof(DateTime) && value is string dateText)
        {
            return DateTime.TryParse(dateText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AllowWhiteSpaces, out DateTime date)
                ? date
                : throw new BadRequestHttpException($"The value for parameter '{definition.Name}' is not valid.");
        }

        if (value is string text && GetParser(target) is { } parser)
        {
            if (!parser(text, out object? result) || (result is null && !definition.IsNullable))
            {
                throw new BadRequestHttpException($"The value for parameter '{definition.Name}' is not valid.");
            }

            return result;
        }

        if (target.IsEnum)
        {
            object parsed;

            try
            {
                parsed = Enum.Parse(target, value.ToString()!, ignoreCase: true);
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                throw InvalidValue(definition, exception);
            }

            if (!IsDefinedEnumValue(target, parsed))
            {
                throw InvalidValue(definition);
            }

            return parsed;
        }

        if (target == typeof(Guid))
        {
            try
            {
                return Guid.Parse(value.ToString()!);
            }
            catch (FormatException exception)
            {
                throw InvalidValue(definition, exception);
            }
        }

        try
        {
            return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            if (TryConvertWithTypeConverter(value, target, definition.IsNullable, out object? converted))
            {
                return converted;
            }

            throw InvalidValue(definition, exception);
        }
    }

    /// <summary>
    /// Enum.Parse accepts any numeric value that fits the underlying type, including values that
    /// are not declared on the enum. Reject those so an endpoint cannot receive undefined states.
    /// </summary>
    private static bool IsDefinedEnumValue(Type enumType, object value)
    {
        if (!enumType.IsDefined(typeof(FlagsAttribute), inherit: false))
        {
            return Enum.IsDefined(enumType, value);
        }

        // Accept any value that is declared exactly. This includes a negative sentinel such as
        // "All = -1", which would otherwise act as a wildcard for every bit combination.
        if (Enum.IsDefined(enumType, value))
        {
            return true;
        }

        ulong allowed = 0;

        foreach (object defined in Enum.GetValues(enumType))
        {
            // Negative sentinels must not widen the mask to every bit. They remain accepted only
            // through the exact-match check above.
            if (!IsNegativeEnumValue(defined))
            {
                allowed |= EnumBits(defined);
            }
        }

        // Undefined combinations are accepted only when every bit is part of a declared,
        // non-negative flag.
        return (EnumBits(value) & ~allowed) == 0;
    }

    private static bool IsNegativeEnumValue(object value)
    {
        Type underlying = Enum.GetUnderlyingType(value.GetType());

        return Type.GetTypeCode(underlying) switch
        {
            TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64 =>
                Convert.ToInt64(value, CultureInfo.InvariantCulture) < 0,
            _ => false
        };
    }

    private static ulong EnumBits(object value)
    {
        // Enum values are boxed as their declared enum type, not as the underlying integer type.
        Type underlying = Enum.GetUnderlyingType(value.GetType());

        return Type.GetTypeCode(underlying) switch
        {
            TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64 =>
                unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture)),
            _ => Convert.ToUInt64(value, CultureInfo.InvariantCulture)
        };
    }

    private static bool TryConvertWithTypeConverter(object value, Type target,
        bool isNullable, out object? converted)
    {
        converted = null;

        TypeConverter converter;

        try
        {
            converter = TypeDescriptor.GetConverter(target);
        }
        catch (NotSupportedException)
        {
            return false;
        }

        if (!converter.CanConvertFrom(typeof(string)))
        {
            return false;
        }

        try
        {
            object? result = converter.ConvertFromInvariantString(value.ToString()!);

            // A converter that returns null cannot satisfy a non-nullable parameter (for example
            // UriConverter maps an empty string to null). Returning true here would pass null to
            // a required parameter and potentially fail later at invocation time.
            if (result is null && !isNullable)
            {
                return false;
            }

            converted = result;

            return true;
        }
        catch (Exception exception) when (exception is FormatException or NotSupportedException or
            ArgumentException or OverflowException or InvalidCastException)
        {
            return false;
        }
    }

    private static BadRequestHttpException InvalidValue(ParameterDefinition definition, Exception? innerException = null) =>
        new($"The value for parameter '{definition.Name}' is not valid for type '{definition.ParameterType.Name}'.",
            innerException ?? new FormatException("The value could not be converted."));
}
