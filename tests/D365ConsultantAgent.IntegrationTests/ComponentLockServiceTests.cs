using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Services;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>F-005: component locks — collision lists the holder, expiry is purged lazily.</summary>
[Collection("postgres")]
public class ComponentLockServiceTests
{
    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public TestTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private const string Tenant = "lock_t";

    private readonly PostgresContainerFixture _fixture;

    public ComponentLockServiceTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<ControlPlaneDbContext> CreateProvisionedContextAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        return new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
    }

    [Fact]
    public async Task Second_run_requesting_a_held_component_gets_a_conflict_listing_the_holder()
    {
        await using var db = await CreateProvisionedContextAsync();
        var service = new ComponentLockService(db, TimeProvider.System);
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();

        var first = await service.AcquireAsync(runA, "WI-6001", [
            new LockRequest("table", "cts_invoice"),
            new LockRequest("column", "cts_invoice.cts_duedate"),
        ]);
        first.Acquired.Should().BeTrue();

        var second = await service.AcquireAsync(runB, "WI-6002", [
            new LockRequest("column", "cts_invoice.cts_duedate"),
            new LockRequest("view", "cts_invoice_overdue"),
        ]);

        second.Acquired.Should().BeFalse();
        var conflict = second.Conflicts.Should().ContainSingle().Subject;
        conflict.HolderRunId.Should().Be(runA);
        conflict.HolderWorkItemId.Should().Be("WI-6001");
        conflict.ComponentId.Should().Be("cts_invoice.cts_duedate");

        // All-or-nothing: the free component must not have been locked for run B.
        (await service.ReleaseAsync(runB)).Should().Be(0);
    }

    [Fact]
    public async Task Reacquiring_own_components_extends_and_release_frees_them()
    {
        await using var db = await CreateProvisionedContextAsync();
        var service = new ComponentLockService(db, TimeProvider.System);
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();

        (await service.AcquireAsync(runA, "WI-6003", [new LockRequest("webresource", "cts_/js/invoice.js")]))
            .Acquired.Should().BeTrue();
        (await service.AcquireAsync(runA, "WI-6003", [new LockRequest("webresource", "cts_/js/invoice.js")]))
            .Acquired.Should().BeTrue("re-acquisition by the same run must extend, not conflict");

        (await service.ReleaseAsync(runA)).Should().Be(1);

        (await service.AcquireAsync(runB, "WI-6004", [new LockRequest("webresource", "cts_/js/invoice.js")]))
            .Acquired.Should().BeTrue("released components must be acquirable by another run");
        await service.ReleaseAsync(runB);
    }

    [Fact]
    public async Task Expired_locks_are_purged_lazily_and_no_longer_block()
    {
        await using var db = await CreateProvisionedContextAsync();
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var service = new ComponentLockService(db, clock);
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();

        (await service.AcquireAsync(runA, "WI-6005", [new LockRequest("table", "cts_contract")], TimeSpan.FromMinutes(5)))
            .Acquired.Should().BeTrue();

        // Still valid → conflict.
        clock.Advance(TimeSpan.FromMinutes(4));
        (await service.AcquireAsync(runB, "WI-6006", [new LockRequest("table", "cts_contract")]))
            .Acquired.Should().BeFalse();

        // Expired → lazily purged, acquisition succeeds.
        clock.Advance(TimeSpan.FromMinutes(2));
        (await service.AcquireAsync(runB, "WI-6006", [new LockRequest("table", "cts_contract")]))
            .Acquired.Should().BeTrue("expired locks must never block an acquisition");

        (await service.ReleaseAsync(runA)).Should().Be(0, "run A's expired lock was purged, not kept");
        await service.ReleaseAsync(runB);
    }
}
