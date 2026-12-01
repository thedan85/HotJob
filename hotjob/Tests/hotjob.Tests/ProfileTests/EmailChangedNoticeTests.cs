using hotjob.Components.Account;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace hotjob.Tests;

public sealed class EmailChangedNoticeTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public async Task NoticeOnlyAppearsForExactFlag(string? flag, bool visible)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Flag"] = flag });
            return (await renderer.RenderComponentAsync<EmailChangedNotice>(parameters)).ToHtmlString();
        });
        Assert.Equal(visible, html.Contains("existing password"));
    }
}
