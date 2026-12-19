// CHG-357 / CHG-358 (loop types Phase 5: ratio, split range, override, feedforward): the member signal roles are optional
// registry roles that are never projected as UNS signal assets; the contract's member_signals and settings blocks are served
// read-only; the new endpoints sit on their own routes. The endpoint tests run the real routing, header-trust auth and
// cplm-api's policies under TestServer (no database: the store's data source is never opened).
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.Auth;
using Traverse.CplmApi.Auth;
using Traverse.CplmApi.Controllers;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class MemberSignalRolesTests
{
    private static readonly string[] Phase5Roles = { "WILD_FLOW", "RATIO_SP", "VP_B", "SEL", "FF", "FF_ON" };

    [Fact]
    public void The_member_signal_roles_are_the_contracts_registry_roles()
    {
        using var doc = JsonDocument.Parse(RoleDefaults.RawJson);
        var fromContract = doc.RootElement.GetProperty("member_signals").EnumerateObject()
            .Select(s => s.Value.GetProperty("registry_role").GetString()).ToList();
        MemberSignals.RegistryRoles.Should().Equal(fromContract);
        MemberSignals.RegistryRoles.Should().Equal(Phase5Roles);
    }

    [Fact]
    public void They_are_optional_registry_roles_and_the_required_ones_are_unchanged()
    {
        CpmLoopRegistryService.RequiredRoles.Should().Equal("PV", "SP", "OP", "MODE");
        CpmLoopRegistryService.OptionalRoles.Should().StartWith(new[] { "VP", "STATUS", "QUALITY", "UPSTREAM", "UTILITY" });
        CpmLoopRegistryService.OptionalRoles.Should().Contain(Phase5Roles);
        Phase5Roles.Should().OnlyContain(r => r.Length <= 16, "cpm.loop_tag_map.signal_role is VARCHAR(16)");
    }

    private static CpmLoopActivateRequest Loop(params string[] roles) =>
        new("FIC2", "probe", "site1", "FIC", Tags: roles.Select(r => new CpmTagMapEntry(r, $"site1/u1/fic2/{r.ToLowerInvariant()}")).ToList());

    [Fact]
    public void A_loop_may_declare_them_and_a_loop_without_them_is_valid_as_before()
    {
        FluentActions.Invoking(() => CpmLoopRegistryService.Validate(Loop("PV", "SP", "OP", "MODE"))).Should().NotThrow();
        FluentActions.Invoking(() => CpmLoopRegistryService.Validate(Loop(new[] { "PV", "SP", "OP", "MODE" }.Concat(Phase5Roles.Select(r => r.ToLowerInvariant())).ToArray())))
            .Should().NotThrow();
        FluentActions.Invoking(() => CpmLoopRegistryService.Validate(Loop("PV", "SP", "OP", "MODE", "RATIO")))
            .Should().Throw<ArgumentException>().WithMessage("Unknown signal role(s): RATIO");
        FluentActions.Invoking(() => CpmLoopRegistryService.Validate(Loop("PV", "SP", "OP", "WILD_FLOW")))
            .Should().Throw<ArgumentException>().WithMessage("Monitoring requires signal roles: MODE", "a member signal never stands in for a required role");
    }

    [Fact]
    public void They_are_never_projected_as_uns_signal_assets()
    {
        CpmLoopRegistryService.StoredSignalRoles.Should().Equal("PV", "SP", "OP", "VP", "MODE");
        CpmLoopRegistryService.StoredSignalRoles.Should().NotIntersectWith(Phase5Roles);
    }

    [Fact]
    public void The_tag_map_check_is_widened_only_where_an_old_one_exists()
    {
        var ddl = MemberSignals.TagMapRoleDdl(CpmLoopRegistryService.RequiredRoles.Concat(CpmLoopRegistryService.OptionalRoles));
        ddl.Should().Contain("NOT LIKE '%WILD_FLOW%'").And.Contain("EXCEPTION WHEN insufficient_privilege");
        ddl.Should().Contain("CHECK (signal_role IN ('PV', 'SP', 'OP', 'MODE', 'VP', 'STATUS', 'QUALITY', 'UPSTREAM', 'UTILITY', 'WILD_FLOW', 'RATIO_SP', 'VP_B', 'SEL', 'FF', 'FF_ON'))");
    }

    [Fact]
    public void The_catalogue_view_carries_every_signal_and_the_settings_per_kind()
    {
        var root = JsonDocument.Parse(MemberSignals.ViewJson()).RootElement;
        var signals = root.GetProperty("signals").EnumerateArray().ToList();
        signals.Select(s => s.GetProperty("registryRole").GetString()).Should().Equal(Phase5Roles);
        var vpB = signals.Single(s => s.GetProperty("role").GetString() == "vp_b");
        vpB.GetProperty("kinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("SPLIT_RANGE");
        vpB.GetProperty("carriedBy").GetString().Should().Be("MASTER");
        vpB.GetProperty("unit").GetString().Should().Be("% open");
        vpB.EnumerateObject().Select(p => p.Name).Should().Equal("role", "registryRole", "kinds", "carriedBy", "unit", "required", "meaning");
        signals.Single(s => s.GetProperty("role").GetString() == "ff_on").GetProperty("required").GetString().Should().StartWith("optional");
        var settings = root.GetProperty("settings");
        settings.EnumerateObject().Select(p => p.Name).Should().Equal("RATIO", "SPLIT_RANGE", "OVERRIDE", "FEEDFORWARD", "CASCADE");
        settings.GetProperty("CASCADE").EnumerateObject().Select(p => p.Name).Should().Equal(StructureSettings.KnownKeys["CASCADE"]);   // CHG-417
        settings.GetProperty("SPLIT_RANGE").EnumerateObject().Select(p => p.Name).Should().Equal(StructureSettings.KnownKeys["SPLIT_RANGE"]);
        settings.GetProperty("RATIO").EnumerateObject().Select(p => p.Name).Should().Equal(StructureSettings.KnownKeys["RATIO"]);
        settings.GetProperty("OVERRIDE").EnumerateObject().Select(p => p.Name).Should().Equal(StructureSettings.KnownKeys["OVERRIDE"]);
        settings.GetProperty("FEEDFORWARD").EnumerateObject().Should().BeEmpty();
    }

    [Theory]
    [InlineData(nameof(CpmStructuresController.MemberSignalCatalogue), "GET", "structures/member-signals")]
    [InlineData(nameof(CpmStructuresController.Readiness), "GET", "structures/{id:guid}/readiness")]
    [InlineData(nameof(CpmStructuresController.DraftReadiness), "POST", "structures/readiness")]
    public void The_new_reads_need_analytics_view(string action, string verb, string template)
    {
        var m = typeof(CpmStructuresController).GetMethod(action)!;
        var route = m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().Single();
        route.HttpMethods.Should().Equal(verb);
        route.Template.Should().Be(template);
        m.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be("analytics.view");
    }

    // ---- under TestServer ----

    private static async Task<(WebApplication App, HttpClient Http)> Start()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:ServicePermissions"] = "" });
        builder.Services.AddControllers().AddApplicationPart(typeof(CpmStructuresController).Assembly);
        builder.AddTraverseAuth();
        CplmPolicies.Register(builder.Services);
        var registry = DispatchProxy.Create<ICpmLoopRegistryService, RoleDefaultsTests.ThrowingRegistry>();
        var db = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");   // never opened
        builder.Services.AddSingleton(new ControlStructureStore(db, registry, NullLogger<ControlStructureStore>.Instance));
        builder.Services.AddSingleton(new CascadePairStore(db, registry, NullLogger<CascadePairStore>.Instance));
        builder.Services.AddSingleton<ICplmAuditEmitter, NoAudit>();
        var app = builder.Build();
        app.UseTraverseAuth();
        app.MapControllers();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private sealed class NoAudit : ICplmAuditEmitter
    {
        public void Emit(string eventType, string userId, string entityType, string entityId, object? after = null) { }
    }

    private static HttpRequestMessage Req(HttpMethod method, string url, string permissions = "analytics.view", object? body = null)
    {
        var r = new HttpRequestMessage(method, url);
        r.Headers.Add("X-Auth-Subject", "engineer-1");
        r.Headers.Add("X-Auth-Permissions", permissions);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    [Fact]
    public async Task The_catalogue_endpoint_answers_the_view_and_needs_analytics_view()
    {
        var (app, http) = await Start();
        await using var _ = app;

        var res = await http.SendAsync(Req(HttpMethod.Get, "/api/v1/cpm/structures/member-signals"));
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadAsStringAsync()).Should().Be(MemberSignals.ViewJson());
        (await http.SendAsync(Req(HttpMethod.Get, "/api/v1/cpm/structures/member-signals", "display.view"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_draft_a_save_would_refuse_gets_the_same_answer_before_any_read()
    {
        var (app, http) = await Start();
        await using var _ = app;

        var res = await http.SendAsync(Req(HttpMethod.Post, "/api/v1/cpm/structures/readiness", body: new
        {
            kind = "SPLIT_RANGE",
            parameters = new { splitDeadBand = 20 },
            members = new[] { new { loopId = "HV1", role = "VALVE_A" } },
        }));

        res.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetString().Should().Be("STRUCTURE_INVALID");
        body.GetProperty("message").GetString().Should().Be(
            "A split range needs its controller, or both valve loops. The split dead band must be a number from 0 to 10.");
    }
}
