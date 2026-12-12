using System.Text;

namespace hotjob.Swagger;

/// <summary>
/// Deterministic Swagger schema ids built from each type's full name.
/// Several DTOs share a simple name across namespaces (two
/// <c>CompanyListItemDto</c>, two <c>PagedResponse&lt;T&gt;</c>, three
/// <c>ReviewListItemDto</c>), so Swashbuckle's default name-only ids collide
/// and <c>GET /swagger/v1/swagger.json</c> fails with a 500. Qualifying by
/// namespace keeps every id unique while staying readable in Swagger UI.
/// This only affects the generated OpenAPI document, never serialization.
/// </summary>
public static class SchemaIds
{
    public static string GetId(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        if (type.IsArray)
        {
            return GetId(type.GetElementType()!) + "Array";
        }

        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            var baseId = Qualify(definition.FullName ?? definition.Name);
            var arguments = type.GetGenericArguments().Select(GetId);
            return baseId + "Of" + string.Join("And", arguments);
        }

        return Qualify(type.FullName ?? type.Name);
    }

    private static string Qualify(string fullName)
    {
        // Drop the shared root namespace; the remainder is still unique
        // within this app and keeps ids shorter (e.g. DTOs.Admin....).
        var name = fullName.StartsWith("hotjob.", StringComparison.OrdinalIgnoreCase)
            ? fullName.Substring("hotjob.".Length)
            : fullName;

        var builder = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '`')
            {
                // Skip the generic arity suffix (`1, `2, ...).
                while (i + 1 < name.Length && char.IsDigit(name[i + 1]))
                {
                    i++;
                }

                continue;
            }

            // Nested-type separator: '_' cannot be confused with the
            // '.' used between namespace segments.
            builder.Append(c == '+' ? '_' : c);
        }

        return builder.ToString();
    }
}
