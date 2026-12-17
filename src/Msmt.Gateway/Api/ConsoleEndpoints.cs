using System.Reflection;

namespace Msmt.Gateway.Api;

/// <summary>Serves the browser test console (Api/Console/index.html, embedded in the assembly) at <c>/</c>.</summary>
public static class ConsoleEndpoints
{
    private static readonly Lazy<string> Page = new(() =>
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Msmt.Gateway.Console.index.html")
            ?? throw new InvalidOperationException("Embedded console page is missing.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    });

    public static void MapConsoleEndpoints(this WebApplication app) =>
        app.MapGet("/", () => Results.Content(Page.Value, "text/html; charset=utf-8")).ExcludeFromDescription();
}
