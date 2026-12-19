// Loop types Phase 2 (CHG-272): cplm-api serves contracts/loop-roles/v1.json read-only. The embedded copy must be the
// contract byte for byte, and the values the engine relies on must be what the SME design says. The endpoint tests run the
// real routing, header-trust auth and cplm-api's policies under TestServer (no database, no Kafka): the store is built
// over a data source that is never opened and a registry that throws if touched.
using System.Net;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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

public sealed class RoleDefaultsTests
{
    private static readonly string[] NineChecks =
        { "MODE", "SP_BEHAVIOUR", "REGION_LIMITS", "CONTROL_ERROR", "EFFORT", "OSCILLATION", "VALVE_SHAPE", "RESPONSE", "INTERACTION" };

    private static string ContractPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; dir is not null && i < 10; i++, dir = dir.Parent)
        {
            var f = Path.Combine(dir.FullName, "contracts", "loop-roles", "v1.json");
            if (File.Exists(f)) return f;
        }
        throw new FileNotFoundException("contracts/loop-roles/v1.json not found above " + AppContext.BaseDirectory);
    }

    private static byte[] EmbeddedBytes()
    {
        using var s = typeof(RoleDefaults).Assembly.GetManifestResourceStream(RoleDefaults.ResourceName)
            ?? throw new InvalidOperationException(RoleDefaults.ResourceName + " is not embedded");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void The_embedded_copy_is_the_contract_byte_for_byte() =>
        EmbeddedBytes().Should().Equal(File.ReadAllBytes(ContractPath()),
            "src/services/cplm-api/Services/Structures/loop-roles.v1.json must be a copy of contracts/loop-roles/v1.json");

    [Fact]
    public void Version_is_1() => RoleDefaults.Version.Should().Be(1);

    [Fact]
    public void The_cascade_roles_carry_the_design_values()
    {
        var master = RoleDefaults.Roles["CASCADE/MASTER"];
        master.NormalModeDefault.Should().Be("AUT");
        master.Checks["VALVE_SHAPE"].Should().Be("OFF");
        master.Checks["CONTROL_ERROR"].Should().Be("WHILE_CLOSED");

        var slave = RoleDefaults.Roles["CASCADE/SLAVE"];
        slave.NormalModeDefault.Should().Be("CAS");
        slave.Checks["SP_BEHAVIOUR"].Should().Be("OFF");
        slave.Checks["VALVE_SHAPE"].Should().Be("WHILE_CLOSED_OR_SP_QUIET");   // CHG-274
        slave.Checks["EFFORT"].Should().Be("WHILE_SP_QUIET");
    }

    [Fact]
    public void Every_role_has_exactly_the_nine_checks_and_every_rule_is_known()
    {
        RoleDefaults.CheckKeys.Keys.Should().BeEquivalentTo(NineChecks);
        RoleDefaults.Roles.Should().NotBeEmpty();
        foreach (var (name, role) in RoleDefaults.Roles)
        {
            role.Checks.Keys.Should().BeEquivalentTo(RoleDefaults.CheckKeys.Keys, $"role {name}");
            role.Checks.Values.Should().OnlyContain(v => RoleDefaults.RuleKeys.ContainsKey(v), $"role {name}");
        }
    }

    [Theory]
    [InlineData("closed_target_share", 0.95)]
    [InlineData("link_tolerance_pct_of_span", 1.0)]
    [InlineData("follow_band_pct_of_span", 3.0)]
    [InlineData("speed_ratio_good", 4.0)]
    [InlineData("speed_ratio_preferred", 10.0)]
    [InlineData("speed_ratio_poor_max", 3.0)]
    [InlineData("master_swing_min_pp", 10.0)]
    public void Pair_thresholds_carry_the_design_values(string name, double expected) =>
        RoleDefaults.PairThresholds[name].Should().Be(expected);

    [Theory]
    [InlineData("cascade/slave")]
    [InlineData("  CASCADE/SLAVE ")]
    public void A_role_is_found_whatever_its_case(string role) =>
        RoleDefaults.Find(role)!.Role.Should().Be("CASCADE/SLAVE");

    // CHG-357 (loop types Phase 5): the Phase 5 rows replace the Phase 2 placeholders SPLIT_RANGE/VALVE_A and FEEDFORWARD/FF_INPUT
    [Theory]
    [InlineData("ratio/ratio_slave", "RATIO/RATIO_SLAVE", "CAS")]
    [InlineData("SPLIT_RANGE/MASTER", "SPLIT_RANGE/MASTER", null)]
    [InlineData("override/candidate", "OVERRIDE/CANDIDATE", null)]
    [InlineData("FEEDFORWARD/SLAVE", "FEEDFORWARD/SLAVE", null)]
    public void The_phase5_roles_are_found_with_engine_phase_5(string query, string role, string? normalMode)
    {
        var r = RoleDefaults.Find(query)!;
        r.Role.Should().Be(role);
        r.EnginePhase.Should().Be(5);
        r.NormalModeDefault.Should().Be(normalMode);
        RoleDefaults.Find("SPLIT_RANGE/VALVE_A").Should().BeNull("the placeholder row is gone");
        RoleDefaults.Find("FEEDFORWARD/FF_INPUT").Should().BeNull("the placeholder row is gone");
    }

    [Fact]
    public void An_unknown_role_is_not_found()
    {
        RoleDefaults.Find("CASCADE/GRANDMASTER").Should().BeNull();
        RoleDefaults.Find("").Should().BeNull();
        RoleDefaults.Find(null).Should().BeNull();
    }

    [Fact]
    public void The_endpoint_needs_analytics_view_and_is_a_get_on_its_own_route()
    {
        var m = typeof(CpmStructuresController).GetMethod(nameof(CpmStructuresController.RoleDefaultSettings))!;
        m.GetCustomAttribute<Microsoft.AspNetCore.Mvc.HttpGetAttribute>()!.Template.Should().Be("structures/role-defaults");
        m.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()!.Policy.Should().Be("analytics.view");
    }

    // ---- the endpoint under TestServer ----

    /// <summary>The endpoint must never reach the registry (or the database): any call throws.</summary>
    public class ThrowingRegistry : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? m, object?[]? args) => throw new NotSupportedException(m?.Name);
    }

    private sealed class NoAudit : ICplmAuditEmitter
    {
        public void Emit(string eventType, string userId, string entityType, string entityId, object? after = null) { }
    }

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
        var registry = DispatchProxy.Create<ICpmLoopRegistryService, ThrowingRegistry>();
        // never opened: NpgsqlDataSource.Create does not connect
        builder.Services.AddSingleton(new ControlStructureStore(
            NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused"), registry, NullLogger<ControlStructureStore>.Instance));
        // CHG-293 gave the controller a CascadePairStore; the host never registered it (every endpoint test answered 500)
        builder.Services.AddSingleton(new CascadePairStore(
            NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused"), registry, NullLogger<CascadePairStore>.Instance));
        builder.Services.AddSingleton<ICplmAuditEmitter, NoAudit>();
        // Phase 3 (CHG-293): the controller also serves GET structures/{id}/response; never opened here
        builder.Services.AddSingleton(new CascadePairStore(NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused")));
        var app = builder.Build();
        app.UseTraverseAuth();
        app.MapControllers();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static HttpRequestMessage Get(string url, string? permissions = "analytics.view")
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        r.Headers.Add("X-Auth-Subject", "engineer-1");
        if (permissions is not null) r.Headers.Add("X-Auth-Permissions", permissions);
        return r;
    }

    private const string Url = "/api/v1/cpm/structures/role-defaults";

    [Fact]
    public async Task The_endpoint_answers_the_contract_as_it_is()
    {
        var (app, http) = await Start();
        await using var _ = app;

        var res = await http.SendAsync(Get(Url));

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await res.Content.ReadAsStringAsync()).Should().Be(RoleDefaults.RawJson);
    }

    [Fact]
    public async Task A_role_query_answers_that_role_and_the_pair_block()
    {
        var (app, http) = await Start();
        await using var _ = app;

        var res = await http.SendAsync(Get(Url + "?role=cascade/slave"));

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("version").GetInt32().Should().Be(1);
        body.GetProperty("roles").EnumerateObject().Select(p => p.Name).Should().Equal("CASCADE/SLAVE");
        body.GetProperty("roles").GetProperty("CASCADE/SLAVE").GetProperty("normal_mode_default").GetString().Should().Be("CAS");
        body.GetProperty("pair").GetProperty("closed_target_share").GetProperty("value").GetDouble().Should().Be(0.95);
    }

    [Fact]
    public async Task A_phase5_role_query_answers_that_role()
    {
        var (app, http) = await Start();
        await using var _ = app;

        var res = await http.SendAsync(Get(Url + "?role=split_range/master"));

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("roles").EnumerateObject().Select(p => p.Name).Should().Equal("SPLIT_RANGE/MASTER");
        body.GetProperty("roles").GetProperty("SPLIT_RANGE/MASTER").GetProperty("checks").GetProperty("VALVE_SHAPE").GetString().Should().Be("PER_VALVE");
        body.GetProperty("member_signals").GetProperty("vp_b").GetProperty("registry_role").GetString().Should().Be("VP_B");
    }

    [Fact]
    public async Task An_unknown_role_is_404_with_the_controller_error_shape()
    {
        var (app, http) = await Start();
        await using var _ = app;

        var res = await http.SendAsync(Get(Url + "?role=CASCADE/NOPE"));

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetString().Should().Be("NOT_FOUND");
        body.GetProperty("message").GetString().Should().Contain("CASCADE/NOPE");
    }

    [Fact]
    public async Task Without_analytics_view_it_is_403()
    {
        var (app, http) = await Start();
        await using var _ = app;

        (await http.SendAsync(Get(Url, "display.view"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
