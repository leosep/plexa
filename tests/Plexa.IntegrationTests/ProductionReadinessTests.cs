using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Plexa.IntegrationTests;

/// <summary>
/// Regresiones de seguridad e interacción: aislamiento entre proyectos, errores de formulario,
/// token antiforgery por cabecera (htmx) y cabeceras de seguridad.
/// </summary>
public class ProductionReadinessTests : IClassFixture<PlexaWebFactory>
{
    private const string Admin = "alex.rivera@dwn.com.do";
    private const string Member = "diego.fernandez@dwn.com.do";
    private readonly PlexaWebFactory _factory;

    public ProductionReadinessTests(PlexaWebFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Responses_CarrySecurityHeaders()
    {
        if (!_factory.Enabled) return;

        using var client = _factory.CreateAnonymousClient();
        var response = await client.GetAsync("/login");

        response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("frame-ancestors 'none'");
    }

    [Fact]
    public async Task Anonymous_NotFound_UsesStyledErrorPage()
    {
        if (!_factory.Enabled) return;

        using var client = _factory.CreateAnonymousClient();
        var response = await client.GetAsync("/no-such-page");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("/css/site.css");
    }

    [Fact]
    public async Task ExpiredSession_OnHtmxRequest_RedirectsTheWholePage()
    {
        if (!_factory.Enabled) return;

        using var client = _factory.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/board");
        request.Headers.Add("HX-Request", "true");
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("HX-Redirect").Single().Should().StartWith("/login");
    }

    [Fact]
    public async Task InvalidTask_Returns422_WithVisibleError()
    {
        if (!_factory.Enabled) return;

        using var client = await _factory.CreateAuthenticatedClientAsync();
        var response = await PostAsync(client, "/tasks", new()
        {
            ["Title"] = "Fechas al revés",
            ["StartDate"] = "2026-05-10",
            ["DueDate"] = "2026-05-01",
            ["EstimateHours"] = "2"
        });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("role=\"alert\"");
    }

    [Fact]
    public async Task DecimalHours_AreReadTheSameInSpanish()
    {
        if (!_factory.Enabled) return;

        using var client = await _factory.CreateAuthenticatedClientAsync();
        (await PostAsync(client, "/culture", new() { ["culture"] = "es", ["returnUrl"] = "/board" }))
            .StatusCode.Should().Be(HttpStatusCode.Redirect);

        var id = await CreateTaskAsync(client, "Tarea con decimales", hours: "2.5");
        var edit = await client.GetStringAsync($"/tasks/{id}/edit");

        edit.Should().MatchRegex("name=\"EstimateHours\"[^>]*value=\"2\\.5\"");
    }

    [Fact]
    public async Task Member_CannotReachTasksOfProjectsTheyDoNotBelongTo()
    {
        if (!_factory.Enabled) return;

        using var admin = await _factory.CreateAuthenticatedClientAsync(Admin);
        var adminPage = await admin.GetStringAsync("/admin/projects");
        var adminId = Regex.Match(adminPage, "name=\"LeadUserId\".*?<option value=\"([0-9a-f-]{36})\"[^>]*>[^<]*Alex", RegexOptions.Singleline).Groups[1].Value;
        adminId.Should().NotBeEmpty();

        (await PostAsync(admin, "/admin/projects", new()
        {
            ["Name"] = "Proyecto reservado",
            ["Client"] = "Interno",
            ["LeadUserId"] = adminId
        })).StatusCode.Should().Be(HttpStatusCode.Redirect);

        var board = await admin.GetStringAsync("/board");
        var projectId = Regex.Match(board, "<option value=\"([0-9a-f-]{36})\"[^>]*>[^<]*Proyecto reservado").Groups[1].Value;
        projectId.Should().NotBeEmpty();
        var taskId = await CreateTaskAsync(admin, "Tarea reservada", projectId: projectId);

        using var member = await _factory.CreateAuthenticatedClientAsync(Member);
        (await member.GetAsync($"/board/detail/{taskId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await member.GetAsync($"/tasks/{taskId}/edit")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await member.GetStringAsync("/search/suggest?q=reservada")).Should().NotContain(taskId);

        await PostAsync(member, $"/tasks/{taskId}", new() { ["Title"] = "Cambiada", ["EstimateHours"] = "1" });
        await PostAsync(member, $"/tasks/{taskId}/delete", []);
        var detail = await admin.GetStringAsync($"/board/detail/{taskId}");
        detail.Should().Contain("Tarea reservada").And.NotContain("Cambiada");
    }

    [Fact]
    public async Task Checklist_WorksWithTokenInHeader_AndIsPersisted()
    {
        if (!_factory.Enabled) return;

        using var client = await _factory.CreateAuthenticatedClientAsync();
        var taskId = await CreateTaskAsync(client, "Tarea con pasos");
        (await PostAsync(client, $"/tasks/{taskId}/checklist", new() { ["text"] = "Primer paso" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await client.GetStringAsync($"/board/detail/{taskId}");
        var toggle = WebUtility.HtmlDecode(
            Regex.Match(detail, "hx-post=\"(/tasks/checklist/[0-9a-f-]{36}/toggle[^\"]*)\"").Groups[1].Value);
        toggle.Should().NotBeEmpty();
        detail.Should().Contain("aria-checked=\"false\"");

        // Igual que htmx: sin campo de formulario, solo la cabecera.
        using var request = new HttpRequestMessage(HttpMethod.Post, toggle)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["taskId"] = taskId })
        };
        request.Headers.Add("X-CSRF-TOKEN", await TokenAsync(client));
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetStringAsync($"/board/detail/{taskId}")).Should().Contain("aria-checked=\"true\"");
    }

    [Fact]
    public async Task OwnMessage_IsNotCountedAsUnread()
    {
        if (!_factory.Enabled) return;

        using var admin = await _factory.CreateAuthenticatedClientAsync(Admin);
        using var create = new HttpRequestMessage(HttpMethod.Post, "/messages/new")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["title"] = "Canal", ["scope"] = "Team" })
        };
        create.Headers.Add("HX-Request", "true");
        create.Headers.Add("X-CSRF-TOKEN", await TokenAsync(admin));
        var thread = (await admin.SendAsync(create)).Headers.GetValues("HX-Redirect").Single().Split('?')[0];

        (await PostAsync(admin, thread, new() { ["body"] = "Hola" })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await admin.GetStringAsync("/projects")).Should().MatchRegex("id=\"messages-badge\"[^>]*hidden");
    }

    private static async Task<string> TokenAsync(HttpClient client)
    {
        var html = await client.GetStringAsync("/settings?section=preferences");
        var token = Regex.Match(html, "name=\"csrf-token\" content=\"([^\"]+)\"").Groups[1].Value;
        token.Should().NotBeEmpty();
        return token;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await TokenAsync(client);
        return await client.PostAsync(url, new FormUrlEncodedContent(fields));
    }

    private static async Task<string> CreateTaskAsync(HttpClient client, string title, string hours = "1", string? projectId = null)
    {
        var fields = new Dictionary<string, string> { ["Title"] = title, ["EstimateHours"] = hours };
        if (projectId is not null)
        {
            fields["ProjectId"] = projectId;
        }

        (await PostAsync(client, "/tasks", fields)).StatusCode.Should().Be(HttpStatusCode.OK);

        var board = await client.GetStringAsync("/board?q=" + Uri.EscapeDataString(title));
        var id = Regex.Match(board, "data-task-card=\"([0-9a-f-]{36})\"").Groups[1].Value;
        id.Should().NotBeEmpty($"la tarea «{title}» debe aparecer en el tablero");
        return id;
    }
}
