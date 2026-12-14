using Microsoft.Extensions.Hosting;

namespace hotjob.Configuration;

public static class DevelopmentEnvironmentFile
{
    public static void Load(ConfigurationManager configuration, IHostEnvironment environment, string currentDirectory)
    {
        if (!environment.IsDevelopment()) return;

        var path = new[]
        {
            Path.Combine(environment.ContentRootPath, ".env.local"),
            Path.Combine(currentDirectory, ".env.local"),
            Path.Combine(currentDirectory, "hotjob", ".env.local")
        }.FirstOrDefault(File.Exists);
        if (path is null) return;

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path))
        {
            var text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            if (text.StartsWith("export ", StringComparison.Ordinal)) text = text[7..].TrimStart();
            var parts = text.Split('=', 2);
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0])) continue;
            var raw = parts[1].Trim();
            if (raw.Length >= 2 && ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\'')))
                raw = raw[1..^1];
            values[parts[0].Trim().Replace("__", ":")] = raw;
        }
        // Existing configuration (command line, environment) wins over .env.local. Treat an empty
        // value as unset: appsettings.json keeps emptied secret slots ("SecretKey": "") on purpose,
        // and without this those keys can never be supplied by .env.local.
        var additions = values.Where(entry => string.IsNullOrWhiteSpace(configuration[entry.Key]))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        configuration.AddInMemoryCollection(additions);
    }
}
