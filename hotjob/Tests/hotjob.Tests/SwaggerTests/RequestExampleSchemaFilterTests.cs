using System.Globalization;
using System.Reflection;
using hotjob.DTOs.Job;
using hotjob.Swagger;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace hotjob.Tests.SwaggerTests;

/// <summary>Swagger examples must stay valid whenever the schema is generated, not only at startup.</summary>
public sealed class RequestExampleSchemaFilterTests
{
    [Fact]
    public void JobExample_ExpiryDate_IsInTheFuture()
    {
        var schema = new OpenApiSchema();
        new RequestExampleSchemaFilter().Apply(schema, ContextFor(typeof(CreateJobRequest)));

        var example = Assert.IsType<OpenApiObject>(schema.Example);
        var expiry = Assert.IsType<OpenApiString>(example["expiryDate"]).Value;
        var parsed = DateTime.Parse(expiry, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        Assert.True(parsed > DateTime.UtcNow, $"expiryDate {expiry} is not in the future.");
    }

    [Fact]
    public void Examples_AreNotFrozenInStaticReadonlyFields()
    {
        var frozen = typeof(RequestExampleSchemaFilter)
            .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(field => field.IsInitOnly)
            .Select(field => field.Name)
            .ToArray();

        Assert.Empty(frozen);
    }

    [Fact]
    public void Program_RegistersAuthorizationOnce()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? program = null;
        while (dir is not null && program is null)
        {
            var candidate = Path.Combine(dir.FullName, "hotjob", "Program.cs");
            if (File.Exists(candidate)) program = File.ReadAllText(candidate);
            dir = dir.Parent;
        }

        if (program is null) return; // Source tree not present (packaged test run).
        Assert.DoesNotContain("AddAuthorizationCore", program);
        Assert.Contains("AddAuthorization()", program);
    }

    private static SchemaFilterContext ContextFor(Type type)
    {
        var contextType = typeof(SchemaFilterContext);
        foreach (var ctor in contextType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            var parameters = ctor.GetParameters();
            if (parameters.Length == 0 || parameters.Any(p => p.ParameterType == typeof(Type)) is false) continue;
            var args = parameters
                .Select(p => p.ParameterType == typeof(Type)
                    ? (object)type
                    : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                .ToArray();
            return (SchemaFilterContext)ctor.Invoke(args);
        }

        throw new InvalidOperationException(
            "No SchemaFilterContext constructor accepting a Type was found: " +
            string.Join("; ", contextType.GetConstructors().Select(c => c.ToString())));
    }
}
