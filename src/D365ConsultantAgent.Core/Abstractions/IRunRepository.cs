using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Persistence of runs, scoped to the current tenant schema.</summary>
public interface IRunRepository
{
    Task<Run> AddAsync(Run run, CancellationToken cancellationToken = default);

    Task<Run?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Run>> ListAsync(RunState? state = null, CancellationToken cancellationToken = default);

    Task UpdateAsync(Run run, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
