using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Design-time factory for `dotnet ef migrations add`. No database connection is opened at
/// design time; the connection string is a placeholder (schema-agnostic migrations).
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ControlPlaneDbContext>
{
    public ControlPlaneDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        builder.UseNpgsql("Host=localhost;Database=d365agent_design_placeholder");
        return new ControlPlaneDbContext(builder.Options);
    }
}
