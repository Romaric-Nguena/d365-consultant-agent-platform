using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;
using Polly;
using Polly.Retry;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// <see cref="IDataverseGateway"/> on the official ServiceClient. The connection is created
/// lazily on first use and reused; transient failures are retried (Polly); connection or
/// credential failures surface as <see cref="DataverseGatewayException"/> with an actionable
/// message — never a raw provider exception.
/// </summary>
public sealed class ServiceClientDataverseGateway : IDataverseGateway, IDisposable
{
    private static readonly ResiliencePipeline Retry = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 2,
            Delay = TimeSpan.FromMilliseconds(300),
            BackoffType = DelayBackoffType.Exponential,
            ShouldHandle = new PredicateBuilder().Handle<TimeoutException>(),
        })
        .Build();

    private readonly DataverseConnectionOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ServiceClient? _client;

    public ServiceClientDataverseGateway(DataverseConnectionOptions options)
    {
        _options = options;
    }

    public async Task<DataverseEnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var who = await Retry.ExecuteAsync(
            async ct => await client.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.WhoAmIRequest(), ct),
            cancellationToken);

        return new DataverseEnvironmentInfo(
            client.ConnectedOrgId,
            client.ConnectedOrgFriendlyName ?? string.Empty,
            client.ConnectedOrgUniqueName ?? string.Empty,
            _options.Url,
            client.ConnectedOrgVersion?.ToString() ?? string.Empty,
            ((Microsoft.Crm.Sdk.Messages.WhoAmIResponse)who).UserId);
    }

    public async Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var query = new QueryExpression("publisher")
        {
            ColumnSet = new ColumnSet("publisherid", "uniquename", "friendlyname", "customizationprefix"),
            Orders = { new OrderExpression("uniquename", OrderType.Ascending) },
        };

        var result = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct),
            cancellationToken);

        return result.Entities
            .Select(e =>
            {
                var uniqueName = e.GetAttributeValue<string>("uniquename") ?? string.Empty;
                return new DataversePublisher(
                    e.Id,
                    uniqueName,
                    e.GetAttributeValue<string>("friendlyname") ?? string.Empty,
                    e.GetAttributeValue<string>("customizationprefix") ?? string.Empty,
                    uniqueName.StartsWith("DefaultPublisher", StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
    }

    public async Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var client = await GetConnectedClientAsync(cancellationToken);

        var solution = new Microsoft.Xrm.Sdk.Entity("solution")
        {
            ["uniquename"] = spec.UniqueName,
            ["friendlyname"] = spec.FriendlyName,
            ["description"] = spec.Description,
            ["version"] = spec.Version,
            ["publisherid"] = new Microsoft.Xrm.Sdk.EntityReference("publisher", spec.PublisherId),
        };

        try
        {
            return await Retry.ExecuteAsync(
                async ct => await client.CreateAsync(solution, ct),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not create solution '{spec.UniqueName}' in '{_options.Url}': {ex.Message}", ex);
        }
    }

    public async Task AddSolutionComponentAsync(
        string solutionUniqueName,
        int componentType,
        Guid componentId,
        bool addRequiredComponents,
        bool doNotIncludeSubcomponents,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Crm.Sdk.Messages.AddSolutionComponentRequest
        {
            SolutionUniqueName = solutionUniqueName,
            ComponentType = componentType,
            ComponentId = componentId,
            AddRequiredComponents = addRequiredComponents,
            DoNotIncludeSubcomponents = doNotIncludeSubcomponents,
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not add component {componentId} (type {componentType}) to '{solutionUniqueName}': {ex.Message}", ex);
        }
    }

    public async Task RemoveSolutionComponentAsync(
        string solutionUniqueName,
        int componentType,
        Guid componentId,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Crm.Sdk.Messages.RemoveSolutionComponentRequest
        {
            SolutionUniqueName = solutionUniqueName,
            ComponentType = componentType,
            ComponentId = componentId,
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not remove component {componentId} (type {componentType}) from '{solutionUniqueName}': {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(
        string solutionUniqueName,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var query = new QueryExpression("solutioncomponent")
        {
            ColumnSet = new ColumnSet("objectid", "componenttype", "rootcomponentbehavior"),
        };
        var solutionLink = query.AddLink("solution", "solutionid", "solutionid");
        solutionLink.LinkCriteria.AddCondition("uniquename", ConditionOperator.Equal, solutionUniqueName);

        var result = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct),
            cancellationToken);

        return result.Entities
            .Select(e => new SolutionComponentInfo(
                e.GetAttributeValue<Guid>("objectid"),
                e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("componenttype")?.Value ?? 0,
                e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("rootcomponentbehavior")?.Value))
            .ToList();
    }

    public async Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(
        string solutionUniqueName,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Crm.Sdk.Messages.RetrieveMissingDependenciesRequest
        {
            SolutionUniqueName = solutionUniqueName,
        };

        try
        {
            var response = (Microsoft.Crm.Sdk.Messages.RetrieveMissingDependenciesResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct),
                cancellationToken);

            var raw = response.EntityCollection.Entities;

            // The platform reports every unsatisfied reference, including the ones pointing at its own
            // out-of-the-box content (a Money column drags in the currency table, its base/rate columns
            // and their relationship). Those are not gaps: they ship with the target environment. We
            // attribute each required component to its owning solution so the caller can tell a real
            // gap from platform plumbing — see DataverseDependency.
            var owners = await RetrieveSolutionOwnersAsync(
                raw.Select(OwningSolutionId)
                   .Where(id => id is not null)
                   .Select(id => id!.Value),
                cancellationToken);

            return raw
                .Select(e =>
                {
                    var solutionId = OwningSolutionId(e);
                    var owner = solutionId is not null && owners.TryGetValue(solutionId.Value, out var found)
                        ? found
                        : (Name: (string?)null, IsManaged: false);

                    return new DataverseDependency(
                        e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("requiredcomponenttype")?.Value ?? 0,
                        e.GetAttributeValue<Guid>("requiredcomponentobjectid"),
                        e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("dependentcomponenttype")?.Value ?? 0,
                        e.GetAttributeValue<Guid>("dependentcomponentobjectid"),
                        owner.Name,
                        owner.IsManaged);
                })
                .ToList();
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not retrieve missing dependencies of '{solutionUniqueName}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Owning solution of a required component, read defensively.
    /// </summary>
    /// <remarks>
    /// <c>RetrieveMissingDependencies</c> types <c>requiredcomponentbasesolutionid</c> inconsistently:
    /// usually an <c>EntityReference</c>, sometimes a bare <c>Guid</c>. Reading it as one or the other
    /// throws <c>InvalidCastException</c> on the rows shaped the other way, and the whole check fails
    /// with a message about casting — which says nothing about dependencies and sends the reader
    /// looking in the wrong place. Found on 29/07/2026 on a FIX containing a relationship.
    ///
    /// Unknown shapes yield <c>null</c>, which the caller treats as "unattributed", and an
    /// unattributed dependency stays <b>blocking</b>. Failing to read an owner can therefore never
    /// loosen the gate.
    /// </remarks>
    internal static Guid? OwningSolutionId(Microsoft.Xrm.Sdk.Entity entity) =>
        entity.Attributes.TryGetValue("requiredcomponentbasesolutionid", out var value)
            ? value switch
            {
                Microsoft.Xrm.Sdk.EntityReference reference => reference.Id,
                Guid id => id,
                _ => null,
            }
            : null;

    /// <summary>
    /// Resolves solution ids to their name and managed flag in a single round trip. Ids that cannot be
    /// resolved are simply absent from the result, which the caller reads as "unattributed" — and an
    /// unattributed dependency stays blocking, so a lookup failure can never loosen the gate.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, (string? Name, bool IsManaged)>> RetrieveSolutionOwnersAsync(
        IEnumerable<Guid> solutionIds,
        CancellationToken cancellationToken)
    {
        var ids = solutionIds.Distinct().Cast<object>().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, (string? Name, bool IsManaged)>();
        }

        var client = await GetConnectedClientAsync(cancellationToken);
        var query = new QueryExpression("solution")
        {
            ColumnSet = new ColumnSet("solutionid", "friendlyname", "uniquename", "ismanaged"),
        };
        query.Criteria.AddCondition("solutionid", ConditionOperator.In, ids);

        var result = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct),
            cancellationToken);

        return result.Entities.ToDictionary(
            e => e.Id,
            e => ((string?)(e.GetAttributeValue<string>("friendlyname")
                    ?? e.GetAttributeValue<string>("uniquename")),
                e.GetAttributeValue<bool>("ismanaged")));
    }

    public async Task<DataversePublisher> GetSolutionPublisherAsync(
        string solutionUniqueName,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var query = new QueryExpression("publisher")
        {
            ColumnSet = new ColumnSet("publisherid", "uniquename", "friendlyname", "customizationprefix"),
        };
        var solutionLink = query.AddLink("solution", "publisherid", "publisherid");
        solutionLink.LinkCriteria.AddCondition("uniquename", ConditionOperator.Equal, solutionUniqueName);

        var result = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct),
            cancellationToken);

        var entity = result.Entities.FirstOrDefault()
            ?? throw new DataverseGatewayException($"Solution '{solutionUniqueName}' was not found in '{_options.Url}'.");

        var uniqueName = entity.GetAttributeValue<string>("uniquename") ?? string.Empty;
        return new DataversePublisher(
            entity.Id,
            uniqueName,
            entity.GetAttributeValue<string>("friendlyname") ?? string.Empty,
            entity.GetAttributeValue<string>("customizationprefix") ?? string.Empty,
            uniqueName.StartsWith("DefaultPublisher", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<DataverseTableCreation> CreateTableAsync(
        DataverseTableSpec spec,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Xrm.Sdk.Messages.CreateEntityRequest
        {
            Entity = new Microsoft.Xrm.Sdk.Metadata.EntityMetadata
            {
                SchemaName = spec.SchemaName,
                DisplayName = new Microsoft.Xrm.Sdk.Label(spec.DisplayName, 1033),
                DisplayCollectionName = new Microsoft.Xrm.Sdk.Label(spec.PluralDisplayName, 1033),
                Description = spec.Description is null ? null : new Microsoft.Xrm.Sdk.Label(spec.Description, 1033),
                OwnershipType = spec.Ownership.ToLowerInvariant() switch
                {
                    SchemaTableOwnership.UserOrTeam => Microsoft.Xrm.Sdk.Metadata.OwnershipTypes.UserOwned,
                    SchemaTableOwnership.Organization => Microsoft.Xrm.Sdk.Metadata.OwnershipTypes.OrganizationOwned,
                    _ => throw new ArgumentException(
                        $"Unsupported ownership '{spec.Ownership}'. Supported: {string.Join(", ", SchemaTableOwnership.Supported)}.",
                        nameof(spec)),
                },
            },
            PrimaryAttribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                SchemaName = spec.PrimaryNameSchemaName,
                MaxLength = 100,
                DisplayName = new Microsoft.Xrm.Sdk.Label(spec.PrimaryNameDisplayName, 1033),
            },
        };

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.CreateEntityResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);
            return new DataverseTableCreation(response.EntityId, response.AttributeId, spec.SchemaName.ToLowerInvariant());
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not create table '{spec.SchemaName}': {ex.Message}", ex);
        }
    }

    public async Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Xrm.Sdk.Messages.CreateAttributeRequest
        {
            EntityName = spec.TableLogicalName,
            Attribute = BuildAttribute(spec),
        };

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.CreateAttributeResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);
            return response.AttributeId;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not create column '{spec.SchemaName}' on '{spec.TableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<DataverseRelationshipCreation> CreateOneToManyRelationshipAsync(
        DataverseRelationshipSpec spec,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Xrm.Sdk.Messages.CreateOneToManyRequest
        {
            OneToManyRelationship = new Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata
            {
                SchemaName = spec.SchemaName,
                ReferencedEntity = spec.ReferencedTable,
                ReferencingEntity = spec.ReferencingTable,
            },
            Lookup = new Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata
            {
                SchemaName = spec.LookupSchemaName,
                DisplayName = new Microsoft.Xrm.Sdk.Label(spec.LookupDisplayName, 1033),
            },
        };

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.CreateOneToManyResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);
            return new DataverseRelationshipCreation(response.RelationshipId, response.AttributeId);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not create relationship '{spec.SchemaName}' ({spec.ReferencedTable} 1:N {spec.ReferencingTable}): {ex.Message}", ex);
        }
    }

    public async Task<Guid> CreateGlobalOptionSetAsync(DataverseOptionSetSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var optionSet = new Microsoft.Xrm.Sdk.Metadata.OptionSetMetadata
        {
            Name = spec.Name,
            DisplayName = new Microsoft.Xrm.Sdk.Label(spec.DisplayName, 1033),
            IsGlobal = true,
            OptionSetType = Microsoft.Xrm.Sdk.Metadata.OptionSetType.Picklist,
        };
        foreach (var label in spec.Options)
        {
            optionSet.Options.Add(new Microsoft.Xrm.Sdk.Metadata.OptionMetadata(
                new Microsoft.Xrm.Sdk.Label(label, 1033), null));
        }

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.CreateOptionSetResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(
                    new Microsoft.Xrm.Sdk.Messages.CreateOptionSetRequest { OptionSet = optionSet }, ct),
                cancellationToken);
            return response.OptionSetId;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not create option set '{spec.Name}': {ex.Message}", ex);
        }
    }

    public async Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var retrieved = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                {
                    LogicalName = spec.TableLogicalName,
                    EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity,
                    RetrieveAsIfPublished = true,
                }, ct), cancellationToken);

            var entity = retrieved.EntityMetadata;
            EnsureUnmanaged(entity.IsManaged, "table", spec.TableLogicalName);

            if (spec.DisplayName is not null)
            {
                entity.DisplayName = new Microsoft.Xrm.Sdk.Label(spec.DisplayName, 1033);
            }

            if (spec.PluralDisplayName is not null)
            {
                entity.DisplayCollectionName = new Microsoft.Xrm.Sdk.Label(spec.PluralDisplayName, 1033);
            }

            if (spec.Description is not null)
            {
                entity.Description = new Microsoft.Xrm.Sdk.Label(spec.Description, 1033);
            }

            await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.UpdateEntityRequest
                {
                    Entity = entity,
                    MergeLabels = true,
                }, ct), cancellationToken);

            return entity.MetadataId ?? Guid.Empty;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not update table '{spec.TableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var retrieved = (Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest
                {
                    EntityLogicalName = spec.TableLogicalName,
                    LogicalName = spec.ColumnLogicalName,
                    RetrieveAsIfPublished = true,
                }, ct), cancellationToken);

            var attribute = retrieved.AttributeMetadata;
            EnsureUnmanaged(attribute.IsManaged, "column", $"{spec.TableLogicalName}.{spec.ColumnLogicalName}");

            if (spec.DisplayName is not null)
            {
                attribute.DisplayName = new Microsoft.Xrm.Sdk.Label(spec.DisplayName, 1033);
            }

            if (spec.Description is not null)
            {
                attribute.Description = new Microsoft.Xrm.Sdk.Label(spec.Description, 1033);
            }

            if (spec.MaxLength is not null)
            {
                switch (attribute)
                {
                    case Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata text:
                        text.MaxLength = spec.MaxLength;
                        break;
                    case Microsoft.Xrm.Sdk.Metadata.MemoAttributeMetadata memo:
                        memo.MaxLength = spec.MaxLength;
                        break;
                    default:
                        throw new DataverseGatewayException(
                            $"maxLength only applies to text/multiline columns ('{spec.ColumnLogicalName}' is {attribute.AttributeTypeName?.Value}).");
                }
            }

            await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.UpdateAttributeRequest
                {
                    EntityName = spec.TableLogicalName,
                    Attribute = attribute,
                    MergeLabels = true,
                }, ct), cancellationToken);

            return attribute.MetadataId ?? Guid.Empty;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not update column '{spec.TableLogicalName}.{spec.ColumnLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var retrieved = (Microsoft.Xrm.Sdk.Messages.RetrieveOptionSetResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveOptionSetRequest
                {
                    Name = spec.Name,
                }, ct), cancellationToken);

            var optionSet = (Microsoft.Xrm.Sdk.Metadata.OptionSetMetadata)retrieved.OptionSetMetadata;
            EnsureUnmanaged(optionSet.IsManaged, "optionset", spec.Name);

            foreach (var label in spec.AddOptions)
            {
                await Retry.ExecuteAsync(
                    async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.InsertOptionValueRequest
                    {
                        OptionSetName = spec.Name,
                        Label = new Microsoft.Xrm.Sdk.Label(label, 1033),
                    }, ct), cancellationToken);
            }

            if (spec.RelabelValue is not null && spec.RelabelLabel is not null)
            {
                await Retry.ExecuteAsync(
                    async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.UpdateOptionValueRequest
                    {
                        OptionSetName = spec.Name,
                        Value = spec.RelabelValue.Value,
                        Label = new Microsoft.Xrm.Sdk.Label(spec.RelabelLabel, 1033),
                        MergeLabels = true,
                    }, ct), cancellationToken);
            }

            return optionSet.MetadataId ?? Guid.Empty;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not update option set '{spec.Name}': {ex.Message}", ex);
        }
    }

    public async Task<DataverseTableInfo> GetTableInfoAsync(string tableLogicalName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                {
                    LogicalName = tableLogicalName,
                    EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity | Microsoft.Xrm.Sdk.Metadata.EntityFilters.Attributes,
                    RetrieveAsIfPublished = true,
                }, ct), cancellationToken);

            var metadata = response.EntityMetadata;
            return new DataverseTableInfo(
                metadata.LogicalName,
                metadata.ObjectTypeCode ?? 0,
                metadata.PrimaryIdAttribute ?? $"{metadata.LogicalName}id",
                metadata.Attributes?.Select(a => a.LogicalName).Where(n => n is not null).Cast<string>().ToList() ?? []);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not read table '{tableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var view = new Microsoft.Xrm.Sdk.Entity("savedquery")
        {
            ["name"] = spec.Name,
            ["returnedtypecode"] = spec.TableLogicalName,
            ["fetchxml"] = spec.FetchXml,
            ["layoutxml"] = spec.LayoutXml,
            ["querytype"] = 0,
        };
        if (spec.Description is not null)
        {
            view["description"] = spec.Description;
        }

        try
        {
            return await Retry.ExecuteAsync(async ct => await client.CreateAsync(view, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not create view '{spec.Name}' on '{spec.TableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<DataverseViewInfo> GetViewAsync(Guid viewId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var view = await Retry.ExecuteAsync(
                async ct => await client.RetrieveAsync(
                    "savedquery", viewId,
                    // #128 : le FetchXML et la disposition viennent AVEC. `update_view_fetchxml`
                    // remplace tout : sans lecture en direct, la seule copie disponible venait de
                    // l'index, et un index perime fait revenir en arriere sans un mot.
                    new ColumnSet("name", "returnedtypecode", "ismanaged", "fetchxml", "layoutxml", "isdefault", "querytype"),
                    ct),
                cancellationToken);

            return new DataverseViewInfo(
                view.Id,
                view.GetAttributeValue<string>("name") ?? string.Empty,
                view.GetAttributeValue<string>("returnedtypecode") ?? string.Empty,
                view.GetAttributeValue<bool?>("ismanaged") ?? false,
                view.GetAttributeValue<string>("fetchxml"),
                view.GetAttributeValue<string>("layoutxml"));
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not read view '{viewId}': {ex.Message}", ex);
        }
    }

    public async Task UpdateViewAsync(Guid viewId, string fetchXml, string layoutXml, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var view = new Microsoft.Xrm.Sdk.Entity("savedquery", viewId)
        {
            ["fetchxml"] = fetchXml,
            ["layoutxml"] = layoutXml,
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.UpdateAsync(view, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not update view '{viewId}': {ex.Message}", ex);
        }
    }

    public async Task PublishTableAsync(string tableLogicalName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Crm.Sdk.Messages.PublishXmlRequest
        {
            ParameterXml = $"<importexportxml><entities><entity>{tableLogicalName}</entity></entities></importexportxml>",
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not publish table '{tableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<DataverseWebResourceInfo?> GetWebResourceAsync(
        string name, bool includeContent = false, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var columns = includeContent
            ? new ColumnSet("webresourceid", "name", "ismanaged", "content")
            : new ColumnSet("webresourceid", "name", "ismanaged");

        var query = new QueryExpression("webresource")
        {
            ColumnSet = columns,
            Criteria = { Conditions = { new ConditionExpression("name", ConditionOperator.Equal, name) } },
        };

        try
        {
            var result = await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);
            var entity = result.Entities.FirstOrDefault();
            return entity is null
                ? null
                : new DataverseWebResourceInfo(
                    entity.Id,
                    entity.GetAttributeValue<string>("name") ?? name,
                    entity.GetAttributeValue<bool?>("ismanaged") ?? false,
                    includeContent ? DecodeContent(entity.GetAttributeValue<string>("content")) : null);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not look up web resource '{name}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Dataverse stores a web resource base64-encoded; we write UTF-8 (see the upsert below), so we
    /// read it back the same way. A payload that does not decode is returned <b>as it came</b>
    /// rather than swallowed: seeing the raw value is what lets someone diagnose it, and returning
    /// null here would say « empty script » when the truth is « unreadable script ».
    /// </summary>
    internal static string? DecodeContent(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return base64;
        }
    }

    public async Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(
        DataverseWebResourceSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var existing = await GetWebResourceAsync(spec.Name, cancellationToken: cancellationToken);
        if (existing is { IsManaged: true })
        {
            throw new DataverseGatewayException(
                $"The web resource '{spec.Name}' is managed and cannot be modified.");
        }

        var content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(spec.JavaScript));

        try
        {
            if (existing is null)
            {
                var entity = new Microsoft.Xrm.Sdk.Entity("webresource")
                {
                    ["name"] = spec.Name,
                    ["displayname"] = spec.DisplayName ?? spec.Name,
                    ["webresourcetype"] = new Microsoft.Xrm.Sdk.OptionSetValue(3), // JScript
                    ["content"] = content,
                };
                if (spec.Description is not null)
                {
                    entity["description"] = spec.Description;
                }

                var id = await Retry.ExecuteAsync(async ct => await client.CreateAsync(entity, ct), cancellationToken);
                return new DataverseWebResourceUpsert(id, true);
            }

            var update = new Microsoft.Xrm.Sdk.Entity("webresource", existing.Id) { ["content"] = content };
            if (spec.DisplayName is not null)
            {
                update["displayname"] = spec.DisplayName;
            }

            if (spec.Description is not null)
            {
                update["description"] = spec.Description;
            }

            await Retry.ExecuteAsync(async ct => await client.UpdateAsync(update, ct), cancellationToken);
            return new DataverseWebResourceUpsert(existing.Id, false);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not upsert web resource '{spec.Name}': {ex.Message}", ex);
        }
    }

    public async Task PublishWebResourceAsync(Guid webResourceId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Crm.Sdk.Messages.PublishXmlRequest
        {
            ParameterXml = $"<importexportxml><webresources><webresource>{webResourceId}</webresource></webresources></importexportxml>",
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not publish web resource '{webResourceId}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Traduit des identifiants de composants en noms (#52). Chaque type se lit ou il vit : les
    /// metadonnees pour une table, une colonne, un jeu d'options ou une relation ; une ligne de
    /// table pour un formulaire, une vue, une web resource ou un plugin.
    ///
    /// <para>Chaque lecture est isolee : un composant introuvable ou d'un type inconnu sort du
    /// dictionnaire sans faire tomber les autres. Un rapport partiellement nomme vaut infiniment
    /// mieux qu'un rapport de GUID.</para>
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, DataverseComponentName>> ResolveComponentNamesAsync(
        IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default)
    {
        var noms = new Dictionary<Guid, DataverseComponentName>();
        if (components is null || components.Count == 0)
        {
            return noms;
        }

        var client = await GetConnectedClientAsync(cancellationToken);

        foreach (var composant in components.DistinctBy(c => c.ComponentId))
        {
            if (noms.ContainsKey(composant.ComponentId))
            {
                continue;
            }

            try
            {
                var nom = Nommer(client, composant);
                if (nom is not null)
                {
                    noms[composant.ComponentId] = nom;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Volontairement muet : nommer est un confort de lecture, pas une garantie.
            }
        }

        return noms;
    }

    private static DataverseComponentName? Nommer(ServiceClient client, DataverseComponentRef composant)
    {
        switch (composant.ComponentType.ToLowerInvariant())
        {
            case "table":
            {
                var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)client.Execute(
                    new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                    {
                        MetadataId = composant.ComponentId,
                        EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity,
                    });
                return new DataverseComponentName(
                    reponse.EntityMetadata.LogicalName,
                    reponse.EntityMetadata.DisplayName?.UserLocalizedLabel?.Label);
            }

            case "column":
            {
                var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse)client.Execute(
                    new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest
                    {
                        MetadataId = composant.ComponentId,
                    });
                return new DataverseComponentName(
                    reponse.AttributeMetadata.LogicalName,
                    reponse.AttributeMetadata.DisplayName?.UserLocalizedLabel?.Label);
            }

            case "optionset":
            {
                var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveOptionSetResponse)client.Execute(
                    new Microsoft.Xrm.Sdk.Messages.RetrieveOptionSetRequest
                    {
                        MetadataId = composant.ComponentId,
                    });
                return new DataverseComponentName(
                    reponse.OptionSetMetadata.Name,
                    reponse.OptionSetMetadata.DisplayName?.UserLocalizedLabel?.Label);
            }

            case "relationship":
            {
                var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveRelationshipResponse)client.Execute(
                    new Microsoft.Xrm.Sdk.Messages.RetrieveRelationshipRequest
                    {
                        MetadataId = composant.ComponentId,
                    });
                return new DataverseComponentName(reponse.RelationshipMetadata.SchemaName);
            }

            default:
            {
                // Les composants qui sont des LIGNES et non des metadonnees.
                var (table, colonneNom, colonneAffichage) = composant.ComponentType.ToLowerInvariant() switch
                {
                    "view" => ("savedquery", "name", (string?)null),
                    "form" => ("systemform", "name", null),
                    "webresource" => ("webresource", "name", "displayname"),
                    "pluginassembly" => ("pluginassembly", "name", null),
                    "plugintype" => ("plugintype", "typename", "friendlyname"),
                    "pluginstep" => ("sdkmessageprocessingstep", "name", null),
                    _ => (null, null, null),
                };

                if (table is null)
                {
                    return null;
                }

                var colonnes = colonneAffichage is null
                    ? new ColumnSet(colonneNom)
                    : new ColumnSet(colonneNom, colonneAffichage);

                var ligne = client.Retrieve(table, composant.ComponentId, colonnes);
                var nom = ligne.GetAttributeValue<string>(colonneNom);
                return string.IsNullOrWhiteSpace(nom)
                    ? null
                    : new DataverseComponentName(
                        nom,
                        colonneAffichage is null ? null : ligne.GetAttributeValue<string>(colonneAffichage));
            }
        }
    }

    /// <summary>
    /// L'icone fournie par la plateforme, documentee sur Learn. Une app sans icone est refusee a la
    /// creation ; imposer au consultant d'en trouver une avant de commencer serait un obstacle
    /// gratuit.
    /// </summary>
    private static readonly Guid IconeParDefaut = Guid.Parse("953b9fac-1e5e-e611-80d6-00155ded156f");

    public async Task<Guid> CreateModelDrivenAppAsync(
        DataverseAppSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var app = new Microsoft.Xrm.Sdk.Entity("appmodule")
        {
            ["name"] = spec.Name,
            ["uniquename"] = spec.UniqueName,
            // Un Guid NU, pas une EntityReference : `AppModule.webresourceid` est typee Uniqueidentifier,
            // contrairement a la plupart des lookups. Constate le 17/08/2026 au premier appel reel —
            // « Type Mismatch: Type of Attribute: AppModule.webresourceid is: System.Guid ». La
            // documentation Web API le montrait deja (`"webresourceid":"953b9fac-..."`), c'est
            // l'habitude qui a traduit en reference.
            ["webresourceid"] = spec.WebResourceId ?? IconeParDefaut,
        };

        if (!string.IsNullOrWhiteSpace(spec.Description))
        {
            app["description"] = spec.Description;
        }

        try
        {
            // Meme geste que pour les commandes : creer ET rattacher en une operation. Ici la
            // raison est plus forte encore — la liste officielle des `componenttype` ne contient
            // AUCUNE entree AppModule (verifie sur Learn le 16/08/2026), donc un
            // `AddSolutionComponent` exigerait un code invente. La plateforme, elle, sait.
            var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest { Target = app };
            request.Parameters["SolutionUniqueName"] = solutionUniqueName;

            var response = (Microsoft.Xrm.Sdk.Messages.CreateResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);

            return response.id;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not create model-driven app '{spec.UniqueName}': {ex.Message}", ex);
        }
    }

    public async Task AddAppComponentsAsync(
        Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default)
    {
        if (components is null || components.Count == 0)
        {
            return;
        }

        var client = await GetConnectedClientAsync(cancellationToken);

        // Le message veut le nom d'ENTITE de chaque composant (savedquery, systemform, sitemap...),
        // pas le code de type de composant de solution : ce sont deux nomenclatures differentes, et
        // les confondre produit un refus peu bavard.
        var references = new Microsoft.Xrm.Sdk.EntityReferenceCollection();
        foreach (var composant in components)
        {
            references.Add(new Microsoft.Xrm.Sdk.EntityReference(
                await NomDEntitePourReferenceAsync(client, composant, cancellationToken),
                composant.ComponentId));
        }

        var request = new Microsoft.Crm.Sdk.Messages.AddAppComponentsRequest
        {
            AppId = appId,
            Components = references,
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not add {components.Count} component(s) to app '{appId}': {ex.Message}", ex);
        }
    }

    public async Task<DataverseAppValidation> ValidateAppAsync(
        Guid appId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        Microsoft.Crm.Sdk.Messages.ValidateAppResponse reponse;
        try
        {
            reponse = (Microsoft.Crm.Sdk.Messages.ValidateAppResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(
                    new Microsoft.Crm.Sdk.Messages.ValidateAppRequest { AppModuleId = appId }, ct),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not validate app '{appId}': {ex.Message}", ex);
        }

        var constats = reponse.AppValidationResponse;
        var problemes = (constats?.ValidationIssueList ?? [])
            .Select(i => new DataverseAppValidationIssue(
                i.ErrorType.ToString(),
                string.IsNullOrWhiteSpace(i.Message) ? "(sans message)" : i.Message))
            .ToList();

        return new DataverseAppValidation(constats?.ValidationSuccess ?? false, problemes);
    }

    public async Task<DataverseSiteMapUpsert> UpsertAppSiteMapAsync(
        Guid appId, string siteMapXml, string uniqueName, string solutionUniqueName,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        var siteMap = new Microsoft.Xrm.Sdk.Entity("sitemap")
        {
            ["sitemapxml"] = siteMapXml,
            ["sitemapname"] = uniqueName,
            ["sitemapnameunique"] = uniqueName,
            // 1 = plan de site D'UNE APPLICATION. A 0, on reecrirait celui de l'organisation.
            ["isappaware"] = true,
        };

        try
        {
            // UPSERT, et le mot compte. Creer sans regarder ajouterait un SECOND plan de site a
            // chaque mise a jour d'une app existante : la navigation deviendrait imprevisible, et
            // rien ne l'aurait signale. Le nom unique etant deterministe (derive de l'app), on
            // retrouve le plan precedent a coup sur.
            var existant = await TrouverSiteMapAsync(client, uniqueName, cancellationToken);
            if (existant is { } siteMapId)
            {
                siteMap.Id = siteMapId;
                await Retry.ExecuteAsync(async ct => await client.UpdateAsync(siteMap, ct), cancellationToken);

                // Le rattachement est idempotent cote plateforme, mais on le rejoue : un plan de
                // site retrouve n'est pas forcement encore rattache a l'app (import partiel,
                // manipulation manuelle).
                await AddAppComponentsAsync(appId, [new DataverseComponentRef("sitemap", siteMapId)], cancellationToken);
                return new DataverseSiteMapUpsert(siteMapId, Created: false);
            }

            var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest { Target = siteMap };
            request.Parameters["SolutionUniqueName"] = solutionUniqueName;

            var response = (Microsoft.Xrm.Sdk.Messages.CreateResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);

            // Cree puis rattache : le plan de site est un composant d'application comme un autre.
            await AddAppComponentsAsync(appId, [new DataverseComponentRef("sitemap", response.id)], cancellationToken);
            return new DataverseSiteMapUpsert(response.id, Created: true);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not create the site map '{uniqueName}' for app '{appId}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Les identifiants des plans de site rattachés à une application. Partagé par la lecture
    /// (<see cref="GetAppSiteMapsAsync"/>) et par la publication, qui doit les nommer explicitement.
    ///
    /// <para>Le lien passe par <c>appmoduleidunique</c>, PAS par <c>appmoduleid</c> : filtrer sur
    /// l'identifiant de l'app rendrait une liste vide <b>sans lever d'erreur</b> — piège fermé en
    /// #111, qu'il serait facile de rouvrir ici.</para>
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> TrouverPlansDeSiteAsync(
        ServiceClient client, Guid appId, CancellationToken cancellationToken)
    {
        var app = await Retry.ExecuteAsync(
            async ct => await client.RetrieveAsync("appmodule", appId, new ColumnSet("appmoduleidunique"), ct),
            cancellationToken);

        var cleDeLien = app.GetAttributeValue<Guid>("appmoduleidunique");
        if (cleDeLien == Guid.Empty)
        {
            return [];
        }

        var liens = new Microsoft.Xrm.Sdk.Query.QueryExpression("appmodulecomponent")
        {
            ColumnSet = new ColumnSet("objectid"),
            TopCount = 50,
        };
        liens.Criteria.AddCondition("appmoduleidunique", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, cleDeLien);
        liens.Criteria.AddCondition("componenttype", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, TypeSiteMap);

        var trouves = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(liens, ct), cancellationToken);

        return [.. trouves.Entities
            .Select(l => l.GetAttributeValue<Guid>("objectid"))
            .Where(id => id != Guid.Empty)];
    }

    public async Task<IReadOnlyList<DataverseSiteMap>> GetAppSiteMapsAsync(
        Guid appId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var plans = new List<DataverseSiteMap>();
            foreach (var siteMapId in await TrouverPlansDeSiteAsync(client, appId, cancellationToken))
            {
                var ligne = await Retry.ExecuteAsync(
                    async ct => await client.RetrieveAsync(
                        "sitemap", siteMapId, new ColumnSet("sitemapxml", "sitemapnameunique"), ct),
                    cancellationToken);

                plans.Add(new DataverseSiteMap(
                    siteMapId,
                    ligne.GetAttributeValue<string>("sitemapnameunique"),
                    ligne.GetAttributeValue<string>("sitemapxml") ?? string.Empty));
            }

            return plans;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not read the site map of app '{appId}': {ex.Message}", ex);
        }
    }

    /// <summary>Code de composant d'application du plan de site (cf. <c>ComponentTypeMap</c>).</summary>
    private const int TypeSiteMap = 62;

    public async Task<Guid?> FindAppByUniqueNameAsync(
        string uniqueName, CancellationToken cancellationToken = default)
    {
        var demande = uniqueName?.Trim() ?? string.Empty;
        if (demande.Length == 0)
        {
            return null;
        }

        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            // Deux formes acceptees : celle demandee, et celle que la plateforme a prefixee de
            // l'editeur. Ne chercher que la premiere, c'est ne jamais retrouver ce qu'on a cree.
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("appmodule")
            {
                ColumnSet = new ColumnSet("appmoduleid", "uniquename"),
                TopCount = 50,
            };
            query.Criteria.FilterOperator = Microsoft.Xrm.Sdk.Query.LogicalOperator.Or;
            query.Criteria.AddCondition("uniquename", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, demande);
            query.Criteria.AddCondition("uniquename", Microsoft.Xrm.Sdk.Query.ConditionOperator.EndsWith, "_" + demande);

            var resultat = await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

            return resultat.Entities.Count == 0 ? null : resultat.Entities[0].Id;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not look up the model-driven app '{demande}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Les composants de l'application <b>tels qu'ils sont PUBLIES</b>.
    ///
    /// <para><b>Ce que la mesure du 18/08/2026 sur client4 a etabli</b>, apres deux diagnostics faux
    /// de ma part. <c>appmodulecomponent</c> ne porte pas l'etat courant : il porte l'etat
    /// <b>publie</b>. Les ajouts et les retraits vont dans un brouillon et ne changent RIEN a ces
    /// lignes tant que <c>PublishXml</c> n'a pas eu lieu. Preuve : deux tables ajoutees, la liste
    /// inchangee ; un retrait, la liste inchangee ; une publication, et les deux tables apparaissent
    /// avec leurs identifiants distincts et leurs vrais noms logiques.</para>
    ///
    /// <para><b>Ce qui m'avait egare.</b> Les lignes lues montraient deux fois le meme identifiant et
    /// le nom « entity » : c'etait l'etat publie d'AVANT le correctif de la reference — la forme
    /// <c>EntityReference("entity", metadataId)</c> faisait ranger a la plateforme les metadonnees de
    /// la table nommee « entity ». Une liste lisible mais perimee est pire qu'une liste absente : on
    /// croit regarder le present. Le tool le dit desormais, et invite a publier.</para>
    ///
    /// <para>Le lien se fait par <c>appmoduleidunique</c>, un lookup vers
    /// <c>appmodule.appmoduleidunique</c> — <b>pas</b> vers <c>appmoduleid</c>. Filtrer sur
    /// l'identifiant de l'app rendrait donc une liste vide, sans erreur.</para>
    /// </summary>
    public async Task<IReadOnlyList<DataverseAppComponent>> ListAppComponentsAsync(
        Guid appId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var app = await Retry.ExecuteAsync(
                async ct => await client.RetrieveAsync("appmodule", appId, new ColumnSet("appmoduleidunique"), ct),
                cancellationToken);

            var cleDeLien = app.GetAttributeValue<Guid>("appmoduleidunique");
            if (cleDeLien == Guid.Empty)
            {
                return [];
            }

            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("appmodulecomponent")
            {
                ColumnSet = new ColumnSet("objectid", "componenttype"),
                TopCount = 500,
            };
            query.Criteria.AddCondition("appmoduleidunique", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, cleDeLien);

            var lignes = await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

            var composants = new List<DataverseAppComponent>();
            var aNommer = new List<DataverseComponentRef>();

            foreach (var lien in lignes.Entities)
            {
                var objectId = lien.GetAttributeValue<Guid>("objectid");
                var code = lien.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("componenttype")?.Value;
                var type = TypeDeComposantApp(code);

                // Le code brut accompagne le type traduit : c'est ce qui permet de constater un
                // ecart entre ce qu'on a demande et ce que la plateforme a range (#112).
                composants.Add(new DataverseAppComponent(
                    code is null ? type : $"{type} (code {code})", objectId));
                if (objectId != Guid.Empty)
                {
                    aNommer.Add(new DataverseComponentRef(type, objectId));
                }
            }

            // Les noms en une passe : une liste de GUID serait le defaut #52 reintroduit la ou on
            // vient de le fermer.
            var noms = await ResolveComponentNamesAsync(aNommer, cancellationToken);
            return [.. composants.Select(c => noms.TryGetValue(c.ComponentId, out var nom)
                ? c with { Name = nom.LogicalName }
                : c)];
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not read the components of app '{appId}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Le jeu d'options de <c>appmodulecomponent.componenttype</c> — qui lui est PROPRE et ne
    /// couvre que ce qu'une application peut contenir (verifie sur Learn le 17/08/2026).
    /// </summary>
    private static string TypeDeComposantApp(int? code) => code switch
    {
        1 => "table",
        26 => "view",
        29 => "businessprocessflow",
        48 => "command",
        59 => "chart",
        60 => "form",
        62 => "sitemap",
        null => "inconnu",
        _ => $"type-{code}",
    };

    public async Task<Guid?> ResolveAppComponentIdAsync(
        string componentType, string name, string? table = null, CancellationToken cancellationToken = default)
    {
        var nom = name?.Trim() ?? string.Empty;
        if (nom.Length == 0)
        {
            return null;
        }

        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            switch (componentType.ToLowerInvariant())
            {
                case "table" or "entity":
                {
                    var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await Retry.ExecuteAsync(
                        async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                        {
                            LogicalName = nom.ToLowerInvariant(),
                            EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity,
                        }, ct),
                        cancellationToken);

                    return reponse.EntityMetadata.MetadataId;
                }

                case "view":
                    return await PremierIdAsync(client, "savedquery", "savedqueryid", "name", nom, "returnedtypecode", table, cancellationToken);

                case "form" or "dashboard":
                    return await PremierIdAsync(client, "systemform", "formid", "name", nom, "objecttypecode", table, cancellationToken);

                case "chart":
                    return await PremierIdAsync(client, "savedqueryvisualization", "savedqueryvisualizationid", "name", nom, "primaryentitytypecode", table, cancellationToken);

                // #117 — les types de composants de SOLUTION que le resolveur ignorait, et qui
                // obligeaient `add_component_segmented`, `remove_component` et
                // `acquire_component_locks` a reclamer un GUID la ou tout le reste accepte un nom.
                case "column" or "attribute":
                {
                    if (string.IsNullOrWhiteSpace(table))
                    {
                        // Deux tables ont souvent une colonne « name » : sans la table proprietaire,
                        // on rendrait celle d'une autre. Un refus vaut mieux qu'une colonne fausse.
                        return null;
                    }

                    var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse)await Retry.ExecuteAsync(
                        async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest
                        {
                            EntityLogicalName = table!.ToLowerInvariant(),
                            LogicalName = nom.ToLowerInvariant(),
                        }, ct),
                        cancellationToken);

                    return reponse.AttributeMetadata.MetadataId;
                }

                case "relationship":
                {
                    var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveRelationshipResponse)await Retry.ExecuteAsync(
                        async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveRelationshipRequest
                        {
                            Name = nom,
                        }, ct),
                        cancellationToken);

                    return reponse.RelationshipMetadata.MetadataId;
                }

                case "optionset":
                {
                    var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveOptionSetResponse)await Retry.ExecuteAsync(
                        async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveOptionSetRequest
                        {
                            Name = nom.ToLowerInvariant(),
                        }, ct),
                        cancellationToken);

                    return reponse.OptionSetMetadata.MetadataId;
                }

                case "webresource":
                    return await PremierIdAsync(
                        client, "webresource", "webresourceid", "name", nom, "name", null, cancellationToken);

                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            // Composant introuvable : c'est une reponse, pas une panne. L'appelant le nommera.
            return null;
        }
    }

    /// <summary>Le premier enregistrement portant ce nom, restreint a sa table quand elle est connue.</summary>
    private static async Task<Guid?> PremierIdAsync(
        ServiceClient client, string entite, string colonneId, string colonneNom, string nom,
        string colonneTable, string? table, CancellationToken cancellationToken)
    {
        var query = new Microsoft.Xrm.Sdk.Query.QueryExpression(entite)
        {
            ColumnSet = new ColumnSet(colonneId),
            TopCount = 2,
        };
        query.Criteria.AddCondition(colonneNom, Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, nom);
        if (!string.IsNullOrWhiteSpace(table))
        {
            query.Criteria.AddCondition(colonneTable, Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, table.ToLowerInvariant());
        }

        var resultat = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

        if (resultat.Entities.Count == 0)
        {
            return null;
        }

        if (resultat.Entities.Count > 1)
        {
            // Deux composants du meme nom : choisir au hasard mettrait le mauvais dans l'application,
            // et personne ne le verrait avant l'ouverture.
            throw new DataverseGatewayException(
                $"Several {entite} carry the name '{nom}'"
                + (string.IsNullOrWhiteSpace(table) ? ": give the owning table." : $" on table {table}.")
                + " Designate the component by its id to lift the ambiguity.");
        }

        return resultat.Entities[0].Id;
    }

    public async Task<IReadOnlyList<DataverseAppSummary>> ListAppsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("appmodule")
            {
                ColumnSet = new ColumnSet("appmoduleid", "name", "uniquename", "ismanaged"),
                TopCount = 200,
            };

            if (!includeManaged)
            {
                query.Criteria.AddCondition("ismanaged", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, false);
            }

            var resultat = await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

            return [.. resultat.Entities.Select(e => new DataverseAppSummary(
                e.Id,
                e.GetAttributeValue<string>("name") ?? string.Empty,
                e.GetAttributeValue<string>("uniquename") ?? string.Empty,
                e.GetAttributeValue<bool>("ismanaged")))];
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not list model-driven apps: {ex.Message}", ex);
        }
    }

    /// <summary>Les colonnes d'identite d'une app canvas — celles que la liste ramene toujours.</summary>
    private static readonly string[] ColonnesCanvas =
    [
        "canvasappid", "name", "displayname", "description", "ismanaged", "canvasapptype",
        "status", "appversion", "createdtime", "lastmodifiedtime", "lastpublishtime", "ownerid",
    ];

    public async Task<IReadOnlyList<DataverseCanvasApp>> ListCanvasAppsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("canvasapp")
            {
                ColumnSet = new ColumnSet(ColonnesCanvas),
                TopCount = 200,
            };

            if (!includeManaged)
            {
                query.Criteria.AddCondition("ismanaged", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, false);
            }

            var resultat = await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

            return [.. resultat.Entities.Select(LireCanvas)];
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not list canvas apps: {ex.Message}", ex);
        }
    }

    public async Task<DataverseCanvasApp?> GetCanvasAppAsync(
        Guid canvasAppId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            // Les deux colonnes de dependances ne sont demandees QU'ICI : elles montent a 768 000
            // caracteres chacune, et les ramener dans la liste noierait la reponse.
            var colonnes = new ColumnSet([.. ColonnesCanvas, "connectionreferences", "databasereferences"]);

            var ligne = await Retry.ExecuteAsync(
                async ct => await client.RetrieveAsync("canvasapp", canvasAppId, colonnes, ct),
                cancellationToken);

            return LireCanvas(ligne) with
            {
                ConnectionReferencesJson = ligne.GetAttributeValue<string>("connectionreferences"),
                DatabaseReferencesJson = ligne.GetAttributeValue<string>("databasereferences"),
            };
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            // « Absente » se distingue de « la plateforme a echoue » : l'appelant doit pouvoir dire
            // « cette app n'existe pas » sans transformer une panne en verdict.
            if (ex.Message.Contains("Does Not Exist", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("does not exist", StringComparison.Ordinal))
            {
                return null;
            }

            throw new DataverseGatewayException($"Could not read canvas app '{canvasAppId}': {ex.Message}", ex);
        }
    }

    /// <summary>Le jeu d'options <c>canvasapp_canvasapptype</c> (verifie sur Learn le 18/08/2026).</summary>
    private static string TypeDAppCanvas(int? code) => code switch
    {
        0 => "classic",
        1 => "component-library",
        2 => "custom-page",
        3 => "unified",
        4 => "code-app",
        5 => "mobile",
        null => "inconnu",
        _ => $"type-{code}",
    };

    private static DataverseCanvasApp LireCanvas(Microsoft.Xrm.Sdk.Entity e) => new(
        e.Id,
        e.GetAttributeValue<string>("name") ?? string.Empty,
        e.GetAttributeValue<string>("displayname") ?? string.Empty,
        e.GetAttributeValue<string>("description"),
        e.GetAttributeValue<bool>("ismanaged"),
        TypeDAppCanvas(e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("canvasapptype")?.Value),
        e.GetAttributeValue<string>("status"),
        e.GetAttributeValue<string>("appversion"),
        e.Contains("createdtime") ? e.GetAttributeValue<DateTime>("createdtime") : null,
        e.Contains("lastmodifiedtime") ? e.GetAttributeValue<DateTime>("lastmodifiedtime") : null,
        e.Contains("lastpublishtime") ? e.GetAttributeValue<DateTime>("lastpublishtime") : null,
        e.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("ownerid")?.Name);

    /// <summary>Les colonnes d'identite d'un flux — celles que la liste ramene toujours.</summary>
    private static readonly string[] ColonnesFlux =
        ["workflowid", "name", "description", "category", "statecode", "ismanaged", "ownerid", "createdon", "modifiedon"];

    public async Task<IReadOnlyList<DataverseFlow>> ListFlowsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("workflow")
            {
                ColumnSet = new ColumnSet(ColonnesFlux),
                TopCount = 300,
            };

            // category 5 = Modern Flow. type 1 = Definition : activer un flux cree une SECONDE ligne
            // de type 2 (Activation), et l'omettre ferait apparaitre chaque flux actif deux fois.
            query.Criteria.AddCondition("category", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, 5);
            query.Criteria.AddCondition("type", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, 1);

            if (!includeManaged)
            {
                query.Criteria.AddCondition("ismanaged", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, false);
            }

            var resultat = await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

            return [.. resultat.Entities.Select(LireFlux)];
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not list cloud flows: {ex.Message}", ex);
        }
    }

    public async Task<DataverseFlow?> GetFlowAsync(Guid flowId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var ligne = await Retry.ExecuteAsync(
                async ct => await client.RetrieveAsync(
                    "workflow", flowId, new ColumnSet([.. ColonnesFlux, "clientdata"]), ct),
                cancellationToken);

            return LireFlux(ligne) with { ClientDataJson = ligne.GetAttributeValue<string>("clientdata") };
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            if (ex.Message.Contains("Does Not Exist", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("does not exist", StringComparison.Ordinal))
            {
                return null;
            }

            throw new DataverseGatewayException($"Could not read flow '{flowId}': {ex.Message}", ex);
        }
    }

    public async Task UpdateFlowClientDataAsync(
        Guid flowId, string clientData, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var maj = new Microsoft.Xrm.Sdk.Entity("workflow", flowId);
            maj["clientdata"] = clientData;

            await Retry.ExecuteAsync(async ct => await client.UpdateAsync(maj, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not update flow '{flowId}': {ex.Message}", ex);
        }
    }

    /// <summary>Jeu d'options <c>workflow.category</c> (verifie sur Learn le 18/08/2026).</summary>
    private static string CategorieDeFlux(int? code) => code switch
    {
        0 => "workflow-classique",
        1 => "dialogue",
        2 => "regle-metier",
        3 => "action",
        4 => "processus-metier",
        5 => "flux-cloud",
        6 => "flux-bureau",
        7 => "flux-ia",
        null => "inconnue",
        _ => $"categorie-{code}",
    };

    /// <summary>Jeu d'options <c>workflow.statecode</c> : 0 Draft, 1 Activated, 2 Suspended.</summary>
    private static string EtatDeFlux(int? code) => code switch
    {
        0 => "Draft",
        1 => "Activated",
        2 => "Suspended",
        null => "inconnu",
        _ => $"etat-{code}",
    };

    private static DataverseFlow LireFlux(Microsoft.Xrm.Sdk.Entity e) => new(
        e.Id,
        e.GetAttributeValue<string>("name") ?? string.Empty,
        e.GetAttributeValue<string>("description"),
        CategorieDeFlux(e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("category")?.Value),
        EtatDeFlux(e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("statecode")?.Value),
        e.GetAttributeValue<bool>("ismanaged"),
        e.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("ownerid")?.Name,
        e.Contains("createdon") ? e.GetAttributeValue<DateTime>("createdon") : null,
        e.Contains("modifiedon") ? e.GetAttributeValue<DateTime>("modifiedon") : null);

    public async Task<bool?> IsAppManagedAsync(Guid appId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var app = await Retry.ExecuteAsync(
                async ct => await client.RetrieveAsync("appmodule", appId, new ColumnSet("ismanaged"), ct),
                cancellationToken);

            return app.GetAttributeValue<bool>("ismanaged");
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            // Application introuvable ou illisible : « je ne sais pas » n'est pas « elle est libre ».
            // L'appelant decidera, et il refusera.
            return null;
        }
    }

    public async Task RemoveAppComponentsAsync(
        Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default)
    {
        if (components is null || components.Count == 0)
        {
            return;
        }

        var client = await GetConnectedClientAsync(cancellationToken);

        var references = new Microsoft.Xrm.Sdk.EntityReferenceCollection();
        foreach (var composant in components)
        {
            references.Add(new Microsoft.Xrm.Sdk.EntityReference(
                AppComponentEntityName(composant.ComponentType), composant.ComponentId));
        }

        var request = new Microsoft.Crm.Sdk.Messages.RemoveAppComponentsRequest
        {
            AppId = appId,
            Components = references,
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not remove {components.Count} component(s) from app '{appId}': {ex.Message}", ex);
        }
    }

    public async Task PublishAppAsync(Guid appId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        // #137 — le plan de site est un composant A PART dans PublishXml, et publier l'application
        // ne le publie pas. Constate le 22/08/2026 : apres reparation des libelles de navigation, le
        // concepteur affichait les bons noms — il lit l'etat COURANT — et l'application en service
        // affichait toujours les anciens, puisqu'elle lit l'etat PUBLIE. Meme distinction que #111.
        //
        // Les deux partent dans la MEME requete : publier l'app puis son plan en deux appels
        // laisserait une fenetre ou l'utilisateur voit une navigation qui ne correspond a rien.
        var plans = await TrouverPlansDeSiteAsync(client, appId, cancellationToken);
        var xmlPlans = plans.Count == 0
            ? string.Empty
            : "<sitemaps>" + string.Concat(plans.Select(p => $"<sitemap>{p}</sitemap>")) + "</sitemaps>";

        var request = new Microsoft.Crm.Sdk.Messages.PublishXmlRequest
        {
            ParameterXml =
                $"<importexportxml><appmodules><appmodule>{appId}</appmodule></appmodules>"
                + xmlPlans
                + "</importexportxml>",
        };

        try
        {
            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not publish app '{appId}': {ex.Message}", ex);
        }
    }

    /// <summary>Le plan de site portant ce nom unique, ou <c>null</c>.</summary>
    private static async Task<Guid?> TrouverSiteMapAsync(
        ServiceClient client, string uniqueName, CancellationToken cancellationToken)
    {
        var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("sitemap")
        {
            ColumnSet = new ColumnSet("sitemapid"),
            TopCount = 1,
        };
        query.Criteria.AddCondition("sitemapnameunique", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, uniqueName);

        var resultat = await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);

        return resultat.Entities.Count == 0 ? null : resultat.Entities[0].Id;
    }

    /// <summary>
    /// Le nom d'entite a porter dans la reference d'un composant.
    ///
    /// <para><b>Cas particulier de la TABLE (#112).</b> Passer <c>EntityReference(« entity », id)</c>
    /// est accepte par la plateforme et <b>range l'identite du TYPE</b>, pas celle de la table :
    /// mesure sur client4 le 17/08/2026, deux tables distinctes se sont retrouvees avec le meme
    /// <c>objectid</c>, celui de la metadonnee nommee <c>entity</c>. Aucune erreur n'etait levee —
    /// meme famille que le 10355 des commandes : un identifiant accepte sans etre compris.</para>
    ///
    /// <para>La reference porte donc le <b>nom logique de la table elle-meme</b>, relu depuis son
    /// <c>MetadataId</c>. Le cout est d'une lecture de metadonnees par table ajoutee, une fois.</para>
    /// </summary>
    private static async Task<string> NomDEntitePourReferenceAsync(
        ServiceClient client, DataverseComponentRef composant, CancellationToken cancellationToken)
    {
        if (composant.ComponentType.ToLowerInvariant() is not ("table" or "entity"))
        {
            return AppComponentEntityName(composant.ComponentType);
        }

        var reponse = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await Retry.ExecuteAsync(
            async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
            {
                MetadataId = composant.ComponentId,
                EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity,
            }, ct),
            cancellationToken);

        var nomLogique = reponse.EntityMetadata?.LogicalName;
        return string.IsNullOrWhiteSpace(nomLogique) ? "entity" : nomLogique!;
    }

    /// <summary>
    /// Le nom d'entite attendu par <c>AddAppComponents</c> pour chaque type semantique. Un type
    /// inconnu est refuse ICI, avec la liste de ce qui est accepte : la plateforme, elle, rendrait
    /// une erreur qui ne dit pas quoi corriger.
    /// </summary>
    private static string AppComponentEntityName(string componentType) =>
        componentType.ToLowerInvariant() switch
        {
            "table" or "entity" => "entity",
            "form" => "systemform",
            "view" => "savedquery",
            "chart" => "savedqueryvisualization",
            "dashboard" => "systemform",
            "sitemap" => "sitemap",
            "businessprocessflow" => "workflow",
            _ => throw new DataverseGatewayException(
                $"Type de composant d'application inconnu : « {componentType} ». "
                + "Attendus : table, form, view, chart, dashboard, sitemap, businessprocessflow."),
        };

    public async Task<byte[]> ExportSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var request = new Microsoft.Crm.Sdk.Messages.ExportSolutionRequest
        {
            SolutionName = solutionUniqueName,
            Managed = false,
        };

        try
        {
            var response = (Microsoft.Crm.Sdk.Messages.ExportSolutionResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);
            return response.ExportSolutionFile;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not export solution '{solutionUniqueName}': {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<DataverseCommandInfo>> ListCommandsAsync(
        string tableLogicalName, int? location = null, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("appaction")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet(
                    // Les trois colonnes d'action sont lues parce que sans elles on ne peut pas
                    // diagnostiquer « le bouton ne fait rien » : on voit le bouton, jamais ce
                    // qu'il execute (proposition #50, constate le 29/07/2026).
                    "appactionid", "uniquename", "buttonlabeltext", "location", "hidden", "ismanaged",
                    "onclickeventjavascriptwebresourceid", "onclickeventjavascriptfunctionname",
                    "onclickeventjavascriptparameters",
                    // L'icone se lit pour la meme raison que les trois colonnes d'action : sans
                    // elle, « ce bouton a l'air inacheve » ne se constate qu'en ouvrant l'app.
                    "fonticon"),
            };
            // Entity-scoped commands carry the table in contextvalue (context = 1 « Entity »).
            query.Criteria.AddCondition("contextvalue", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, tableLogicalName);
            if (location is not null)
            {
                query.Criteria.AddCondition("location", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, location.Value);
            }

            var found = await Retry.ExecuteAsync(async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);
            return found.Entities
                .Select(e => new DataverseCommandInfo(
                    e.Id,
                    e.GetAttributeValue<string>("uniquename") ?? string.Empty,
                    e.GetAttributeValue<string>("buttonlabeltext"),
                    e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("location")?.Value ?? 0,
                    e.GetAttributeValue<bool>("hidden"),
                    e.GetAttributeValue<bool>("ismanaged"),
                    e.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("onclickeventjavascriptwebresourceid")?.Name,
                    e.GetAttributeValue<string>("onclickeventjavascriptfunctionname"),
                    e.GetAttributeValue<string>("onclickeventjavascriptparameters"),
                    e.GetAttributeValue<string>("fonticon")))
                .OrderBy(c => c.UniqueName, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not list the commands of '{tableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<Guid> CreateCommandAsync(
        DataverseCommandSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var command = new Microsoft.Xrm.Sdk.Entity("appaction")
            {
                ["name"] = spec.Label,
                ["uniquename"] = spec.UniqueName,
                ["buttonlabeltext"] = spec.Label,
                // context 1 = Entity: the command belongs to one table, not to every app.
                ["context"] = new Microsoft.Xrm.Sdk.OptionSetValue(1),
                ["contextvalue"] = spec.TableLogicalName,
                ["location"] = new Microsoft.Xrm.Sdk.OptionSetValue(spec.Location),
                ["onclickeventtype"] = new Microsoft.Xrm.Sdk.OptionSetValue(spec.OnClickEventType),
                ["type"] = new Microsoft.Xrm.Sdk.OptionSetValue(0),
                ["hidden"] = false,
                ["buttontooltipdescription"] = spec.Tooltip,
                ["fonticon"] = spec.FontIcon,
            };

            if (spec.Sequence is not null)
            {
                command["sequence"] = spec.Sequence.Value;
            }

            if (spec.OnClickEventType == 2)
            {
                var webResource = await FindWebResourceIdAsync(client, spec.JavaScriptWebResourceName!, cancellationToken);
                command["onclickeventjavascriptfunctionname"] = spec.JavaScriptFunction;
                command["onclickeventjavascriptparameters"] = spec.JavaScriptParameters ?? string.Empty;
                command["onclickeventjavascriptwebresourceid"] =
                    new Microsoft.Xrm.Sdk.EntityReference("webresource", webResource);
            }

            // `SolutionUniqueName` sur la requete de creation : la plateforme cree ET rattache en
            // une seule operation. C'est ce qui rend le geste atomique — un `Create` suivi d'un
            // `AddSolutionComponent` laissait une fenetre ou l'echec du second abandonnait une
            // personnalisation qu'aucune solution ne possede, donc jamais exportee ni tracee
            // (constate le 29/07/2026 en jouant T4 : le bouton existait, hors FIX).
            //
            // Benefice second, non negligeable : c'est la plateforme qui determine le type de
            // composant. Le code numerique que nous tenions a la main (10355) etait faux ici — elle
            // l'interpretait comme `appactionmigration` alors que l'enregistrement est un
            // `appaction`. Ne plus l'ecrire, c'est ne plus pouvoir se tromper.
            var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest { Target = command };
            request.Parameters["SolutionUniqueName"] = solutionUniqueName;

            var response = (Microsoft.Xrm.Sdk.Messages.CreateResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(request, ct), cancellationToken);

            return response.id;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not create the command '{spec.UniqueName}': {ex.Message}", ex);
        }
    }

    public async Task UpdateCommandAsync(
        Guid commandId, DataverseCommandUpdate update, string solutionUniqueName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var command = new Microsoft.Xrm.Sdk.Entity("appaction", commandId);
            if (update.Label is not null)
            {
                command["buttonlabeltext"] = update.Label;
                command["name"] = update.Label;
            }

            if (update.Tooltip is not null)
            {
                command["buttontooltipdescription"] = update.Tooltip;
            }

            if (update.FontIcon is not null)
            {
                command["fonticon"] = update.FontIcon;
            }

            if (update.Sequence is not null)
            {
                command["sequence"] = update.Sequence.Value;
            }

            if (update.Hidden is not null)
            {
                command["hidden"] = update.Hidden.Value;
            }

            // Modifiable independamment de la fonction : c'est souvent le SEUL correctif necessaire
            // quand un bouton « ne repond pas » — la fonction est bonne, l'argument manque.
            if (update.JavaScriptParameters is not null)
            {
                command["onclickeventjavascriptparameters"] = update.JavaScriptParameters;
            }

            if (update.JavaScriptFunction is not null)
            {
                command["onclickeventtype"] = new Microsoft.Xrm.Sdk.OptionSetValue(2);
                command["onclickeventjavascriptfunctionname"] = update.JavaScriptFunction;
                if (update.JavaScriptWebResourceName is not null)
                {
                    var webResource = await FindWebResourceIdAsync(client, update.JavaScriptWebResourceName, cancellationToken);
                    command["onclickeventjavascriptwebresourceid"] =
                        new Microsoft.Xrm.Sdk.EntityReference("webresource", webResource);
                }
            }

            // Meme raison qu'a la creation : le rattachement voyage AVEC l'ecriture. Modifier un
            // bouton puis echouer a le rattacher laisserait la modification hors de la FIX, donc
            // absente de la livraison — un ecart silencieux entre l'environnement et ce qu'on livre.
            var request = new Microsoft.Xrm.Sdk.Messages.UpdateRequest { Target = command };
            request.Parameters["SolutionUniqueName"] = solutionUniqueName;

            await Retry.ExecuteAsync(async ct => await client.ExecuteAsync(request, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not update the command '{commandId}': {ex.Message}", ex);
        }
    }

    private async Task<Guid> FindWebResourceIdAsync(
        ServiceClient client, string name, CancellationToken cancellationToken)
    {
        var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("webresource")
        {
            ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("webresourceid"),
        };
        query.Criteria.AddCondition("name", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, name);
        var found = await Retry.ExecuteAsync(async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);
        return found.Entities.FirstOrDefault()?.Id
            ?? throw new DataverseGatewayException(
                $"JavaScript web resource '{name}' does not exist: create it first (upsert_webresource).");
    }

    public async Task<DataversePluginPackageResult> RegisterPluginPackageAsync(
        DataversePluginPackageSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var package = new Microsoft.Xrm.Sdk.Entity("pluginpackage")
            {
                ["name"] = spec.UniqueName,
                ["uniquename"] = spec.UniqueName,
                ["content"] = Convert.ToBase64String(spec.Content),
                ["version"] = spec.Version,
            };

            var existing = FindOneByAttribute(client, "pluginpackage", "pluginpackageid", "uniquename", spec.UniqueName);
            Guid packageId;
            if (existing is not null)
            {
                package.Id = packageId = existing.Id;
                await Retry.ExecuteAsync(async ct => await client.UpdateAsync(package, ct), cancellationToken);
            }
            else
            {
                packageId = await Retry.ExecuteAsync(async ct => await client.CreateAsync(package, ct), cancellationToken);
            }

            // Dataverse extrait le paquet et crée LUI-MÊME l'assembly et les types : on ne les écrit
            // pas, on les relit. Un type absent après extraction signale un paquet mal formé ou une
            // classe qui n'implémente pas IPlugin — mieux vaut le dire que d'échouer plus loin, à
            // l'enregistrement du step.
            var assembly = FindOneByAttribute(client, "pluginassembly", "pluginassemblyid", "packageid", packageId.ToString())
                ?? FindAssemblyByPackageAsync(client, packageId);

            var typeIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (var typeName in spec.PluginTypeNames)
            {
                var type = FindOneByAttribute(client, "plugintype", "plugintypeid", "typename", typeName);
                if (type is null)
                {
                    missing.Add(typeName);
                }
                else
                {
                    typeIds[typeName] = type.Id;
                }
            }

            if (missing.Count > 0)
            {
                throw new DataverseGatewayException(
                    $"Package '{spec.UniqueName}' was written, but Dataverse did not find "
                    + $"{string.Join(", ", missing)} in it. Check that these classes implement IPlugin "
                    + "and that they really are in the packaged assembly.");
            }

            return new DataversePluginPackageResult(packageId, assembly?.Id ?? Guid.Empty, typeIds);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException(
                $"Could not register plugin package '{spec.UniqueName}': {ex.Message}", ex);
        }
    }

    private static Microsoft.Xrm.Sdk.Entity? FindOneByAttribute(
        ServiceClient client, string entity, string idAttribute, string attribute, string value)
    {
        var query = new QueryExpression(entity) { ColumnSet = new ColumnSet(idAttribute) };
        query.Criteria.AddCondition(attribute, ConditionOperator.Equal, value);
        return client.RetrieveMultiple(query).Entities.FirstOrDefault();
    }

    /// <summary>L'assembly produit par l'extraction du paquet, via sa référence <c>packageid</c>.</summary>
    private static Microsoft.Xrm.Sdk.Entity? FindAssemblyByPackageAsync(ServiceClient client, Guid packageId)
    {
        var query = new QueryExpression("pluginassembly") { ColumnSet = new ColumnSet("pluginassemblyid") };
        query.Criteria.AddCondition("packageid", ConditionOperator.Equal, packageId);
        return client.RetrieveMultiple(query).Entities.FirstOrDefault();
    }

    public async Task<DataversePluginAssemblyResult> RegisterPluginAssemblyAsync(
        DataversePluginAssemblySpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            Microsoft.Xrm.Sdk.Entity? FindOne(string entity, string idAttribute, string attribute, string value)
            {
                var query = new Microsoft.Xrm.Sdk.Query.QueryExpression(entity)
                {
                    ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet(idAttribute),
                };
                query.Criteria.AddCondition(attribute, Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, value);
                return client.RetrieveMultiple(query).Entities.FirstOrDefault();
            }

            // Sandbox isolation (2) + database source type (0): the only combination allowed
            // on online environments.
            var assembly = new Microsoft.Xrm.Sdk.Entity("pluginassembly")
            {
                ["name"] = spec.Name,
                ["content"] = Convert.ToBase64String(spec.Content),
                ["isolationmode"] = new Microsoft.Xrm.Sdk.OptionSetValue(2),
                ["sourcetype"] = new Microsoft.Xrm.Sdk.OptionSetValue(0),
                ["version"] = spec.Version,
                ["culture"] = "neutral",
                ["publickeytoken"] = string.Empty,
            };

            var existingAssembly = FindOne("pluginassembly", "pluginassemblyid", "name", spec.Name);
            Guid assemblyId;
            if (existingAssembly is not null)
            {
                assembly.Id = assemblyId = existingAssembly.Id;

                // ⚠️ AVANT la mise a jour du contenu : les types que la nouvelle assembly ne
                // contient plus doivent disparaitre, sinon Dataverse REFUSE la mise a jour —
                // « PluginType [X] not found in PluginAssembly ». Constate le 04/08/2026 en
                // realignant un plugin livre : renommer une classe est un geste banal de TMA, et
                // D365ConsultantAgent n'avait aucun moyen de l'accompagner.
                await RemoveOrphanedTypesAsync(client, existingAssembly.Id, spec.PluginTypeNames, cancellationToken);

                await Retry.ExecuteAsync(async ct => await client.UpdateAsync(assembly, ct), cancellationToken);
            }
            else
            {
                assemblyId = await Retry.ExecuteAsync(async ct => await client.CreateAsync(assembly, ct), cancellationToken);
            }

            var typeIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var typeName in spec.PluginTypeNames)
            {
                var existingType = FindOne("plugintype", "plugintypeid", "typename", typeName);
                if (existingType is not null)
                {
                    typeIds[typeName] = existingType.Id;
                    continue;
                }

                var pluginType = new Microsoft.Xrm.Sdk.Entity("plugintype")
                {
                    ["typename"] = typeName,
                    ["friendlyname"] = typeName,
                    ["name"] = typeName,
                    ["pluginassemblyid"] = new Microsoft.Xrm.Sdk.EntityReference("pluginassembly", assemblyId),
                };
                typeIds[typeName] = await Retry.ExecuteAsync(
                    async ct => await client.CreateAsync(pluginType, ct), cancellationToken);
            }

            return new DataversePluginAssemblyResult(assemblyId, typeIds);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not register plugin assembly '{spec.Name}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Supprime les types de plugin d'une assembly que sa <b>nouvelle version ne contient plus</b>.
    ///
    /// <para><b>Pourquoi c'est indispensable.</b> Dataverse refuse de mettre a jour une assembly
    /// dont un type enregistre a disparu du binaire : « PluginType [X] not found in PluginAssembly ».
    /// Sans ce nettoyage, renommer ou supprimer une classe de plugin — un geste banal de refactor —
    /// est tout simplement impossible.</para>
    ///
    /// <para><b>Et pourquoi c'est etroitement garde.</b> Un type encore reference par des etapes
    /// n'est PAS supprime : on refuse, en nommant les etapes. Les supprimer d'autorite reviendrait a
    /// desactiver du comportement metier en silence, au detour d'une mise a jour d'assembly — c'est
    /// exactement le genre d'effet de bord qu'on ne doit jamais avoir a decouvrir en production. Le
    /// retrait des etapes reste un geste explicite (<c>remove_step</c>), soumis a la gate d'ecriture
    /// et au criblage des actions critiques.</para>
    /// </summary>
    private static async Task RemoveOrphanedTypesAsync(
        ServiceClient client, Guid assemblyId, IReadOnlyList<string> nouveauxTypes, CancellationToken cancellationToken)
    {
        var requete = new Microsoft.Xrm.Sdk.Query.QueryExpression("plugintype")
        {
            ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("plugintypeid", "typename"),
        };
        requete.Criteria.AddCondition(
            "pluginassemblyid", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, assemblyId);

        var existants = (await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(requete, ct), cancellationToken)).Entities;

        var attendus = new HashSet<string>(nouveauxTypes, StringComparer.Ordinal);
        foreach (var type in existants)
        {
            var nom = type.GetAttributeValue<string>("typename") ?? string.Empty;
            if (attendus.Contains(nom))
            {
                continue;
            }

            var etapes = new Microsoft.Xrm.Sdk.Query.QueryExpression("sdkmessageprocessingstep")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("name"),
            };
            etapes.Criteria.AddCondition(
                "eventhandler", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, type.Id);

            var attachees = (await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(etapes, ct), cancellationToken)).Entities;

            if (attachees.Count > 0)
            {
                var noms = string.Join(", ", attachees.Select(e => e.GetAttributeValue<string>("name")));
                throw new DataverseGatewayException(
                    $"Type '{nom}' has vanished from the assembly, but {attachees.Count} step(s) "
                    + $"still reference it: {noms}. Remove them first (remove_step) — deleting them here "
                    + "would silently disable business behaviour, in the middle of an update.");
            }

            await Retry.ExecuteAsync(
                async ct => await client.DeleteAsync("plugintype", type.Id, ct), cancellationToken);
        }
    }

    public async Task<Guid> RegisterPluginStepAsync(
        DataversePluginStepSpec spec, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            Guid Single(string entity, string idAttribute, params (string Attribute, object Value)[] conditions)
            {
                var query = new Microsoft.Xrm.Sdk.Query.QueryExpression(entity)
                {
                    ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet(idAttribute),
                };
                foreach (var (attribute, value) in conditions)
                {
                    query.Criteria.AddCondition(attribute, Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, value);
                }

                var found = client.RetrieveMultiple(query).Entities.FirstOrDefault();
                return found?.Id ?? Guid.Empty;
            }

            var pluginTypeId = Single("plugintype", "plugintypeid", ("typename", spec.PluginTypeName));
            if (pluginTypeId == Guid.Empty)
            {
                throw new DataverseGatewayException(
                    $"Plugin type '{spec.PluginTypeName}' is not deployed in the environment: push the assembly first.");
            }

            var messageId = Single("sdkmessage", "sdkmessageid", ("name", spec.Message));
            if (messageId == Guid.Empty)
            {
                throw new DataverseGatewayException($"Unknown SDK message '{spec.Message}'.");
            }

            // The filter binds the message to the table: without it the step would fire for
            // every table carrying that message.
            var filterId = Single("sdkmessagefilter", "sdkmessagefilterid",
                ("sdkmessageid", messageId), ("primaryobjecttypecode", spec.TableLogicalName));
            if (filterId == Guid.Empty)
            {
                throw new DataverseGatewayException(
                    $"Message '{spec.Message}' is not available on table '{spec.TableLogicalName}'.");
            }

            var step = new Microsoft.Xrm.Sdk.Entity("sdkmessageprocessingstep")
            {
                ["name"] = spec.StepName,
                ["eventhandler"] = new Microsoft.Xrm.Sdk.EntityReference("plugintype", pluginTypeId),
                ["sdkmessageid"] = new Microsoft.Xrm.Sdk.EntityReference("sdkmessage", messageId),
                ["sdkmessagefilterid"] = new Microsoft.Xrm.Sdk.EntityReference("sdkmessagefilter", filterId),
                ["stage"] = new Microsoft.Xrm.Sdk.OptionSetValue(spec.Stage),
                ["mode"] = new Microsoft.Xrm.Sdk.OptionSetValue(spec.Mode),
                ["rank"] = 1,
                ["supporteddeployment"] = new Microsoft.Xrm.Sdk.OptionSetValue(0),
                ["filteringattributes"] = spec.FilteringAttributes.Count == 0
                    ? null
                    : string.Join(",", spec.FilteringAttributes),
            };

            // ⚠️ L'identité d'un step est ce qu'il FAIT, pas son libellé (#95).
            //
            // Cette recherche portait sur le seul `name`. Or ce nom est fourni par l'appelant, ou
            // dérivé par défaut du type complet : deux agents — ou le même à deux tickets d'écart —
            // le formulent différemment pour exactement le même travail. Le 14/08/2026, un ticket a
            // ainsi ajouté « PostUpdate: Update of contoso_expense » à côté du
            // « Contoso.ExpensePlugins.contoso_expense.PostUpdate: Update of contoso_expense » pose
            // la veille : **le plugin s'est mis à tourner deux fois** sur chaque création et chaque
            // modification, sans qu'aucun contrôle ne s'allume — `exportReady` vert, Solution
            // Checker vert, et la vérification à l'écran passe puisque le calcul est idempotent.
            //
            // Sur un plugin qui envoie un e-mail ou numérote une pièce, le même doublon est un
            // incident de production. On cherche donc d'abord le step qui sert le même
            // (type, message, table) : c'est lui qu'on met à jour, son nom compris.
            var existingId = Single("sdkmessageprocessingstep", "sdkmessageprocessingstepid",
                ("eventhandler", pluginTypeId), ("sdkmessageid", messageId), ("sdkmessagefilterid", filterId));

            // Repli sur le nom : un step pose autrement (console, autre outil) reste rattrapable.
            if (existingId == Guid.Empty)
            {
                existingId = Single("sdkmessageprocessingstep", "sdkmessageprocessingstepid", ("name", spec.StepName));
            }
            Guid stepId;
            if (existingId != Guid.Empty)
            {
                step.Id = existingId;
                await Retry.ExecuteAsync(async ct => await client.UpdateAsync(step, ct), cancellationToken);
                stepId = existingId;
            }
            else
            {
                stepId = await Retry.ExecuteAsync(async ct => await client.CreateAsync(step, ct), cancellationToken);
            }

            await UpsertStepImagesAsync(client, stepId, spec, cancellationToken);
            return stepId;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not register step '{spec.StepName}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Pose les images du step, en les remplaçant si le ticket est rejoué.
    ///
    /// <para><c>messagepropertyname</c> est le paramètre de la requête qui désigne la ligne, et il
    /// <b>dépend du message</b> : <c>Target</c> pour Update et Delete, mais <c>Id</c> pour Create —
    /// à la création, la requête ne porte pas encore d'entité identifiée. Se tromper donne une image
    /// vide à l'exécution, sans erreur d'enregistrement. On refuse donc les messages dont on ne
    /// connaît pas la réponse plutôt que d'en inventer une.</para>
    /// </summary>
    private async Task UpsertStepImagesAsync(
        ServiceClient client, Guid stepId, DataversePluginStepSpec spec, CancellationToken cancellationToken)
    {
        if (spec.Images is null)
        {
            return;
        }

        var propriete = spec.Message.ToLowerInvariant() switch
        {
            "create" => "Id",
            "update" or "delete" => "Target",
            _ => throw new DataverseGatewayException(
                $"Images are not tooled for message '{spec.Message}': the request parameter that "
                + "designates the row varies from one message to the next, and guessing it would give "
                + "an empty image at run time. Covered messages: Create, Update, Delete."),
        };

        foreach (var image in spec.Images)
        {
            var enregistrement = new Microsoft.Xrm.Sdk.Entity("sdkmessageprocessingstepimage")
            {
                ["sdkmessageprocessingstepid"] =
                    new Microsoft.Xrm.Sdk.EntityReference("sdkmessageprocessingstep", stepId),
                ["name"] = image.Alias,
                ["entityalias"] = image.Alias,
                ["imagetype"] = new Microsoft.Xrm.Sdk.OptionSetValue(image.IsPreImage ? 0 : 1),
                ["messagepropertyname"] = propriete,
                ["attributes"] = image.Attributes.Count == 0 ? null : string.Join(",", image.Attributes),
            };

            // Rejeu : une image du même alias sur le même step est mise à jour, pas dupliquée.
            var requete = new Microsoft.Xrm.Sdk.Query.QueryExpression("sdkmessageprocessingstepimage")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("sdkmessageprocessingstepimageid"),
            };
            requete.Criteria.AddCondition(
                "sdkmessageprocessingstepid", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, stepId);
            requete.Criteria.AddCondition(
                "entityalias", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, image.Alias);

            var existante = client.RetrieveMultiple(requete).Entities.FirstOrDefault();
            if (existante is not null)
            {
                enregistrement.Id = existante.Id;
                await Retry.ExecuteAsync(async ct => await client.UpdateAsync(enregistrement, ct), cancellationToken);
            }
            else
            {
                await Retry.ExecuteAsync(async ct => await client.CreateAsync(enregistrement, ct), cancellationToken);
            }
        }
    }

    public async Task<Guid?> FindPluginStepAsync(string stepName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("sdkmessageprocessingstep")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("sdkmessageprocessingstepid"),
            };
            query.Criteria.AddCondition("name", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, stepName);
            var found = client.RetrieveMultiple(query).Entities.FirstOrDefault();
            return found?.Id;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not look up step '{stepName}': {ex.Message}", ex);
        }
    }

    public async Task SetPluginStepStateAsync(Guid stepId, bool disabled, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            // sdkmessageprocessingstep : statecode 0=Enabled/1=Disabled, statuscode 1=Enabled/2=Disabled.
            var step = new Microsoft.Xrm.Sdk.Entity("sdkmessageprocessingstep", stepId)
            {
                ["statecode"] = new Microsoft.Xrm.Sdk.OptionSetValue(disabled ? 1 : 0),
                ["statuscode"] = new Microsoft.Xrm.Sdk.OptionSetValue(disabled ? 2 : 1),
            };
            await Retry.ExecuteAsync(async ct => await client.UpdateAsync(step, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not change the state of step '{stepId}': {ex.Message}", ex);
        }
    }

    public async Task DeletePluginStepAsync(Guid stepId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            await Retry.ExecuteAsync(async ct => await client.DeleteAsync("sdkmessageprocessingstep", stepId, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not delete step '{stepId}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Remplit le secret depuis <see cref="DataverseConnectionOptions.SecretProvider"/> s'il est
    /// différé. Renvoie une **copie** : les options d'origine sont partagées par le cache de
    /// passerelles, on ne les mute pas. Un secret déjà présent (configuration d'hôte, tests) est
    /// laissé tel quel — aucune régression pour les chemins qui n'utilisent pas de coffre.
    /// </summary>
    private static async Task<DataverseConnectionOptions> ResolveSecretAsync(
        DataverseConnectionOptions options, CancellationToken cancellationToken)
    {
        var alreadyKnown = options.AuthMode == DataverseAuthMode.ClientSecret
            ? options.ClientSecret
            : options.Password;

        if (options.SecretProvider is null || !string.IsNullOrEmpty(alreadyKnown))
        {
            return options;
        }

        var secret = await options.SecretProvider(cancellationToken);

        return new DataverseConnectionOptions
        {
            Url = options.Url,
            AuthMode = options.AuthMode,
            ClientId = options.ClientId,
            TenantId = options.TenantId,
            Username = options.Username,
            RedirectUri = options.RedirectUri,
            ClientSecret = options.AuthMode == DataverseAuthMode.ClientSecret ? secret : options.ClientSecret,
            Password = options.AuthMode == DataverseAuthMode.ClientSecret ? options.Password : secret,
        };
    }

    public async Task<IReadOnlyList<DataversePluginRegistration>> ListPluginRegistrationsAsync(
        string? assemblyName = null,
        string? tableLogicalName = null,
        bool includeManaged = false,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            // Trois requêtes plutôt qu'une jointure à trois niveaux : les jointures externes de
            // QueryExpression renvoient des colonnes aliasées difficiles à lire, et une assembly sans
            // step (ou un type sans step) doit rester visible — c'est justement une information utile.
            var assemblyQuery = new QueryExpression("pluginassembly")
            {
                ColumnSet = new ColumnSet("pluginassemblyid", "name", "version", "ismanaged"),
            };
            if (!includeManaged)
            {
                assemblyQuery.Criteria.AddCondition("ismanaged", ConditionOperator.Equal, false);
            }

            if (!string.IsNullOrWhiteSpace(assemblyName))
            {
                assemblyQuery.Criteria.AddCondition("name", ConditionOperator.Like, $"%{assemblyName}%");
            }

            var assemblies = (await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(assemblyQuery, ct), cancellationToken)).Entities;
            if (assemblies.Count == 0)
            {
                return [];
            }

            var typeQuery = new QueryExpression("plugintype")
            {
                ColumnSet = new ColumnSet("plugintypeid", "typename", "pluginassemblyid"),
            };
            typeQuery.Criteria.AddCondition(
                "pluginassemblyid", ConditionOperator.In, assemblies.Select(a => (object)a.Id).ToArray());
            var types = (await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(typeQuery, ct), cancellationToken)).Entities;

            var stepsByType = types.Count == 0
                ? []
                : await RetrieveStepsAsync(client, types.Select(t => t.Id), tableLogicalName, cancellationToken);

            var result = assemblies
                .Select(a => new DataversePluginRegistration(
                    a.Id,
                    a.GetAttributeValue<string>("name") ?? string.Empty,
                    a.GetAttributeValue<string>("version"),
                    a.GetAttributeValue<bool>("ismanaged"),
                    types
                        .Where(t => t.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("pluginassemblyid")?.Id == a.Id)
                        .Select(t => new DataversePluginTypeInfo(
                            t.Id,
                            t.GetAttributeValue<string>("typename") ?? string.Empty,
                            stepsByType.GetValueOrDefault(t.Id, [])))
                        .OrderBy(t => t.TypeName, StringComparer.Ordinal)
                        .ToList()))
                .ToList();

            // Filtrer par table ne doit pas laisser des assemblies vides en réponse : demander « ce qui
            // tourne sur account » et recevoir dix assemblies sans step serait du bruit.
            return string.IsNullOrWhiteSpace(tableLogicalName)
                ? result.OrderBy(a => a.AssemblyName, StringComparer.Ordinal).ToList()
                : result.Where(a => a.Types.Any(t => t.Steps.Count > 0))
                        .OrderBy(a => a.AssemblyName, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not list plugin registrations: {ex.Message}", ex);
        }
    }

    public async Task<DataversePluginTraceReport> ReadPluginTracesAsync(
        PluginTraceQuery query,
        CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var setting = await ReadTraceSettingAsync(client, cancellationToken);

            // Le réglage est lu AVANT les traces, et l'appelant repart tout de suite quand il est
            // éteint : interroger `plugintracelog` sur un environnement sans journalisation rendrait
            // une liste vide indiscernable d'un « aucune erreur ».
            if (setting == PluginTraceSetting.Off)
            {
                return new DataversePluginTraceReport(
                    setting, [], PluginTraceDiagnostics.Describe(setting, query, 0));
            }

            var since = DateTime.UtcNow.AddMinutes(
                -Math.Clamp(query.SinceMinutes, 1, PluginTraceDiagnostics.RetentionMinutes));
            var traceQuery = new QueryExpression("plugintracelog")
            {
                ColumnSet = new ColumnSet(
                    "plugintracelogid", "createdon", "typename", "messagename", "primaryentity",
                    "depth", "mode", "performanceexecutionduration", "exceptiondetails",
                    "messageblock", "correlationid"),
                TopCount = Math.Clamp(query.MaxResults, 1, 100),
            };
            traceQuery.AddOrder("createdon", OrderType.Descending);
            traceQuery.Criteria.AddCondition("createdon", ConditionOperator.OnOrAfter, since);

            if (!string.IsNullOrWhiteSpace(query.TypeName))
            {
                traceQuery.Criteria.AddCondition("typename", ConditionOperator.Like, $"%{query.TypeName}%");
            }

            if (!string.IsNullOrWhiteSpace(query.MessageName))
            {
                traceQuery.Criteria.AddCondition("messagename", ConditionOperator.Equal, query.MessageName);
            }

            if (!string.IsNullOrWhiteSpace(query.TableLogicalName))
            {
                traceQuery.Criteria.AddCondition(
                    "primaryentity", ConditionOperator.Equal, query.TableLogicalName.ToLowerInvariant());
            }

            if (query.CorrelationId is { } correlation)
            {
                traceQuery.Criteria.AddCondition("correlationid", ConditionOperator.Equal, correlation);
            }

            if (query.OnlyErrors)
            {
                traceQuery.Criteria.AddCondition("exceptiondetails", ConditionOperator.NotNull);
            }

            var rows = (await Retry.ExecuteAsync(
                async ct => await client.RetrieveMultipleAsync(traceQuery, ct), cancellationToken)).Entities;

            var traces = rows
                .Select(ToTrace)
                // `NotNull` laisse passer la chaîne vide, que la plateforme écrit sur une exécution
                // saine : le filtre se termine donc ici, sinon « erreurs seules » rendrait du succès.
                .Where(t => !query.OnlyErrors || t.HasException)
                .ToList();

            return new DataversePluginTraceReport(
                setting, traces, PluginTraceDiagnostics.Describe(setting, query, traces.Count));
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not read plugin traces: {ex.Message}", ex);
        }
    }

    private static DataversePluginTrace ToTrace(Microsoft.Xrm.Sdk.Entity row)
    {
        var exception = PluginTraceDiagnostics.Truncate(
            row.GetAttributeValue<string>("exceptiondetails"), out var exceptionCut);
        var block = PluginTraceDiagnostics.Truncate(
            row.GetAttributeValue<string>("messageblock"), out var blockCut);

        return new DataversePluginTrace(
            row.Id,
            row.GetAttributeValue<DateTime>("createdon").ToUniversalTime(),
            row.GetAttributeValue<string>("typename") ?? string.Empty,
            row.GetAttributeValue<string>("messagename"),
            row.GetAttributeValue<string>("primaryentity"),
            row.GetAttributeValue<int>("depth"),
            row.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("mode")?.Value == 1 ? "Asynchronous" : "Synchronous",
            row.GetAttributeValue<int>("performanceexecutionduration"),
            !string.IsNullOrWhiteSpace(exception),
            exception,
            block,
            exceptionCut || blockCut,
            row.GetAttributeValue<Guid?>("correlationid"));
    }

    private static async Task<PluginTraceSetting> ReadTraceSettingAsync(
        ServiceClient client, CancellationToken cancellationToken)
    {
        var query = new QueryExpression("organization")
        {
            ColumnSet = new ColumnSet("plugintracelogsetting"),
            TopCount = 1,
        };

        var rows = (await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken)).Entities;

        // Une identité applicative peut ne pas avoir le droit de lire `organization`. Dans ce cas on
        // rend `Unknown` — pas `Off` : annoncer « la trace est éteinte » sur une lecture ratée serait
        // une affirmation inventée, exactement ce que ce tool existe pour éviter.
        return rows.Count == 0
            ? PluginTraceSetting.Unknown
            : rows[0].GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("plugintracelogsetting")?.Value switch
            {
                0 => PluginTraceSetting.Off,
                1 => PluginTraceSetting.ExceptionsOnly,
                2 => PluginTraceSetting.All,
                _ => PluginTraceSetting.Unknown,
            };
    }

    private async Task<Dictionary<Guid, IReadOnlyList<DataversePluginStepInfo>>> RetrieveStepsAsync(
        ServiceClient client, IEnumerable<Guid> typeIds, string? tableLogicalName, CancellationToken cancellationToken)
    {
        var query = new QueryExpression("sdkmessageprocessingstep")
        {
            ColumnSet = new ColumnSet(
                "sdkmessageprocessingstepid", "name", "stage", "mode", "statecode",
                "filteringattributes", "sdkmessageid", "eventhandler"),
        };
        query.Criteria.AddCondition("eventhandler", ConditionOperator.In, typeIds.Select(id => (object)id).ToArray());

        // La table visée n'est pas sur le step : elle vit sur son filtre de message. Jointure externe,
        // car un step global (sans filtre) est légitime et doit rester visible.
        var filter = query.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.LeftOuter);
        filter.EntityAlias = "f";
        filter.Columns = new ColumnSet("primaryobjecttypecode");
        if (!string.IsNullOrWhiteSpace(tableLogicalName))
        {
            filter.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, tableLogicalName.ToLowerInvariant());
        }

        var steps = (await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken)).Entities;
        var imagesParStep = await RetrieveStepImagesAsync(client, steps.Select(s => s.Id), cancellationToken);

        return steps
            .GroupBy(s => s.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("eventhandler")!.Id)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<DataversePluginStepInfo>)g
                    .Select(s => new DataversePluginStepInfo(
                        s.Id,
                        s.GetAttributeValue<string>("name") ?? string.Empty,
                        s.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("sdkmessageid")?.Name,
                        (s.GetAttributeValue<Microsoft.Xrm.Sdk.AliasedValue>("f.primaryobjecttypecode")?.Value as string),
                        s.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("stage")?.Value ?? 0,
                        s.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("mode")?.Value ?? 0,
                        // statecode : 0 = Enabled, 1 = Disabled.
                        s.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("statecode")?.Value == 1,
                        s.GetAttributeValue<string>("filteringattributes"),
                        imagesParStep.GetValueOrDefault(s.Id)))
                    .OrderBy(s => s.Name, StringComparer.Ordinal)
                    .ToList());
    }

    /// <summary>
    /// Les images de ces steps, par step.
    ///
    /// <para>Rendues <b>lisibles</b> le 03/08/2026, le jour même où elles sont devenues écrivables :
    /// sans lecture, la seule preuve qu'une image existe serait la réponse de l'écriture qui l'a
    /// créée. Une affirmation, pas une mesure — et toute la journée a montré ce que valent les
    /// affirmations non vérifiées.</para>
    /// </summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<DataverseStepImageInfo>>> RetrieveStepImagesAsync(
        ServiceClient client, IEnumerable<Guid> stepIds, CancellationToken cancellationToken)
    {
        var ids = stepIds.Select(id => (object)id).ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        var query = new QueryExpression("sdkmessageprocessingstepimage")
        {
            ColumnSet = new ColumnSet("entityalias", "imagetype", "attributes", "sdkmessageprocessingstepid"),
        };
        query.Criteria.AddCondition("sdkmessageprocessingstepid", ConditionOperator.In, ids);

        var images = (await Retry.ExecuteAsync(
            async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken)).Entities;

        return images
            .GroupBy(i => i.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("sdkmessageprocessingstepid")!.Id)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<DataverseStepImageInfo>)g
                    .Select(i => new DataverseStepImageInfo(
                        i.GetAttributeValue<string>("entityalias") ?? string.Empty,
                        // imagetype : 0 = PreImage, 1 = PostImage, 2 = les deux.
                        i.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("imagetype")?.Value != 1,
                        i.GetAttributeValue<string>("attributes")))
                    .OrderBy(i => i.Alias, StringComparer.Ordinal)
                    .ToList());
    }

    public async Task<Guid> CreatePublisherAsync(DataversePublisherSpec spec, CancellationToken cancellationToken = default)
    {
        if (spec.OptionValuePrefix is < 10000 or > 99999)
        {
            throw new DataverseGatewayException("Publisher option value prefix must be between 10000 and 99999.");
        }

        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var publisher = new Microsoft.Xrm.Sdk.Entity("publisher")
            {
                ["uniquename"] = spec.UniqueName,
                ["friendlyname"] = spec.FriendlyName,
                ["customizationprefix"] = spec.Prefix.ToLowerInvariant(),
                ["customizationoptionvalueprefix"] = spec.OptionValuePrefix,
            };
            return await Retry.ExecuteAsync(async ct => await client.CreateAsync(publisher, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not create publisher '{spec.UniqueName}': {ex.Message}", ex);
        }
    }

    public async Task<DataverseFormInfo> GetFormAsync(
        string tableLogicalName, string? formName = null, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("systemform")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("name", "objecttypecode", "ismanaged", "formxml", "type"),
                Criteria =
                {
                    Conditions =
                    {
                        new Microsoft.Xrm.Sdk.Query.ConditionExpression(
                            "objecttypecode", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, tableLogicalName.ToLowerInvariant()),
                        // Type 2 = Main form: the only kind the semantic operations target.
                        new Microsoft.Xrm.Sdk.Query.ConditionExpression(
                            "type", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, 2),
                    },
                },
            };
            if (!string.IsNullOrWhiteSpace(formName))
            {
                query.Criteria.AddCondition("name", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, formName);
            }

            var forms = (await Retry.ExecuteAsync(async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken)).Entities;
            var form = forms.FirstOrDefault()
                ?? throw new DataverseGatewayException(formName is null
                    ? $"Table '{tableLogicalName}' has no main form."
                    : $"Table '{tableLogicalName}' has no main form named '{formName}'.");

            var choisiParDefaut = string.IsNullOrWhiteSpace(formName);
            var nom = form.GetAttributeValue<string>("name") ?? string.Empty;

            // Les voisins ne coutent rien : la requete les a deja ramenes pour choisir le premier.
            // Les taire, c'est laisser un `Libraries: []` passer pour « aucun script sur la table ».
            var autres = forms
                .Where(f => f.Id != form.Id)
                .Select(f => f.GetAttributeValue<string>("name") ?? string.Empty)
                .Where(n => n.Length > 0)
                .ToList();

            return new DataverseFormInfo(
                form.Id,
                nom,
                form.GetAttributeValue<string>("objecttypecode") ?? tableLogicalName,
                form.GetAttributeValue<bool>("ismanaged"),
                form.GetAttributeValue<string>("formxml") ?? string.Empty,
                choisiParDefaut,
                autres);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not read the form of '{tableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task UpdateFormXmlAsync(Guid formId, string formXml, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var form = new Microsoft.Xrm.Sdk.Entity("systemform", formId) { ["formxml"] = formXml };
            await Retry.ExecuteAsync(async ct => await client.UpdateAsync(form, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not update the form '{formId}': {ex.Message}", ex);
        }
    }

    public async Task DeleteSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("solution")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("solutionid", "ismanaged"),
                Criteria =
                {
                    Conditions =
                    {
                        new Microsoft.Xrm.Sdk.Query.ConditionExpression(
                            "uniquename", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, solutionUniqueName),
                    },
                },
            };
            var solution = (await Retry.ExecuteAsync(async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken))
                .Entities.FirstOrDefault()
                ?? throw new DataverseGatewayException($"Solution '{solutionUniqueName}' does not exist: nothing to delete.");

            if (solution.GetAttributeValue<bool>("ismanaged"))
            {
                throw new DataverseGatewayException(
                    $"Solution '{solutionUniqueName}' is managed: D365ConsultantAgent never deletes managed solutions.");
            }

            await Retry.ExecuteAsync(async ct => await client.DeleteAsync("solution", solution.Id, ct), cancellationToken);
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not delete solution '{solutionUniqueName}': {ex.Message}", ex);
        }
    }

    public async Task<string> GetTableLogicalNameByMetadataIdAsync(Guid metadataId, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                {
                    MetadataId = metadataId,
                    EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity,
                    RetrieveAsIfPublished = true,
                }, ct), cancellationToken);
            return response.EntityMetadata.LogicalName;
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not resolve table metadata id '{metadataId}': {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<MetadataTableSnapshot>> RetrieveAllTablesAsync(CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);

        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.RetrieveAllEntitiesResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveAllEntitiesRequest
                {
                    EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity | Microsoft.Xrm.Sdk.Metadata.EntityFilters.Attributes,
                    RetrieveAsIfPublished = true,
                }, ct), cancellationToken);

            return response.EntityMetadata
                .Select(e => new MetadataTableSnapshot(
                    e.LogicalName,
                    e.DisplayName?.UserLocalizedLabel?.Label,
                    e.Description?.UserLocalizedLabel?.Label,
                    e.IsCustomEntity ?? false,
                    e.IsManaged ?? false,
                    (e.Attributes ?? [])
                        .Where(a => a.AttributeOf is null) // skip virtual companions (…name/…type)
                        .Select(a => new MetadataColumnSnapshot(
                            a.LogicalName,
                            a.AttributeTypeName?.Value ?? a.AttributeType?.ToString() ?? "unknown",
                            a.DisplayName?.UserLocalizedLabel?.Label,
                            a.IsCustomAttribute ?? false,
                            a.RequiredLevel?.Value.ToString() ?? "None"))
                        .OrderBy(a => a.LogicalName, StringComparer.Ordinal)
                        .ToList()))
                .OrderBy(e => e.LogicalName, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not retrieve the tables metadata: {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<MetadataSolutionSnapshot>> ListSolutionsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var entities = await QueryAllAsync(
            "solution",
            new ColumnSet("uniquename", "friendlyname", "version", "ismanaged"),
            query => query.AddLink("publisher", "publisherid", "publisherid").Columns = new ColumnSet("uniquename"),
            cancellationToken);

        return entities
            .Select(e => new MetadataSolutionSnapshot(
                e.GetAttributeValue<string>("uniquename") ?? string.Empty,
                e.GetAttributeValue<string>("friendlyname"),
                e.GetAttributeValue<string>("version"),
                e.GetAttributeValue<bool?>("ismanaged") ?? false,
                (e.GetAttributeValue<Microsoft.Xrm.Sdk.AliasedValue>("publisher1.uniquename")?.Value as string)))
            .OrderBy(s => s.UniqueName, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<IReadOnlyList<MetadataFormSnapshot>> ListFormsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var entities = await QueryAllAsync(
            "systemform",
            new ColumnSet("name", "objecttypecode", "type", "ismanaged", "formxml"),
            configure: null,
            cancellationToken);

        return entities
            .Select(e => new MetadataFormSnapshot(
                e.Id,
                e.GetAttributeValue<string>("name") ?? string.Empty,
                e.GetAttributeValue<string>("objecttypecode") ?? string.Empty,
                e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("type")?.Value ?? 0,
                e.GetAttributeValue<bool?>("ismanaged") ?? false,
                e.GetAttributeValue<string>("formxml")))
            .OrderBy(f => f.TableLogicalName, StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .ThenBy(f => f.Id)
            .ToList();
    }

    public async Task<IReadOnlyList<MetadataViewSnapshot>> ListViewsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        // #123 : `isdefault` et `querytype` viennent avec. Sans eux, un agent qui doit toucher « la
        // vue par defaut » ne peut que la deviner par convention — c'est ce qui est arrive le
        // 21/08/2026 sur le ticket 204, ou la livraison a repose sur une supposition.
        var entities = await QueryAllAsync(
            "savedquery",
            new ColumnSet("name", "returnedtypecode", "ismanaged", "fetchxml", "isdefault", "querytype"),
            configure: null,
            cancellationToken);

        return entities
            .Select(e => new MetadataViewSnapshot(
                e.Id,
                e.GetAttributeValue<string>("name") ?? string.Empty,
                e.GetAttributeValue<string>("returnedtypecode") ?? string.Empty,
                e.GetAttributeValue<bool?>("ismanaged") ?? false,
                e.GetAttributeValue<string>("fetchxml"),
                e.GetAttributeValue<bool?>("isdefault") ?? false,
                NomDeQueryType(e.GetAttributeValue<int?>("querytype"))))
            .OrderBy(v => v.TableLogicalName, StringComparer.Ordinal)
            .ThenBy(v => v.Name, StringComparer.Ordinal)
            .ThenBy(v => v.Id)
            .ToList();
    }

    /// <summary>
    /// A quoi sert une vue (<c>savedquery.querytype</c>), en clair (#123).
    ///
    /// <para>Les valeurs nommees ici sont celles qu'on rencontre en TMA. Le reste sort en
    /// <c>querytype-&lt;code&gt;</c> plutot que sous un nom invente : montrer un nombre est
    /// desagreable, affirmer un mauvais nom est trompeur — et c'est le meme parti pris que
    /// <c>TypeDeComposantApp</c>.</para>
    /// </summary>
    private static string? NomDeQueryType(int? code) => code switch
    {
        null => null,
        0 => "main",
        1 => "advanced-search",
        2 => "sub-grid",
        4 => "quick-find",
        8 => "reporting",
        16 => "offline-filter",
        64 => "lookup",
        _ => $"querytype-{code}",
    };

    public async Task<IReadOnlyList<MetadataPluginStepSnapshot>> ListPluginStepsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var entities = await QueryAllAsync(
            "sdkmessageprocessingstep",
            new ColumnSet("name", "stage", "mode", "eventhandler", "sdkmessageid", "ishidden"),
            configure: null,
            cancellationToken);

        return entities
            .Where(e => e.GetAttributeValue<Microsoft.Xrm.Sdk.BooleanManagedProperty>("ishidden")?.Value != true)
            .Select(e => new MetadataPluginStepSnapshot(
                e.Id,
                e.GetAttributeValue<string>("name") ?? string.Empty,
                e.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("sdkmessageid")?.Name,
                null,
                e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("stage")?.Value ?? 0,
                e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("mode")?.Value ?? 0,
                e.GetAttributeValue<Microsoft.Xrm.Sdk.EntityReference>("eventhandler")?.Name))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ThenBy(p => p.Id)
            .ToList();
    }

    public async Task<IReadOnlyList<MetadataFlowSnapshot>> ListFlowsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var entities = await QueryAllAsync(
            "workflow",
            new ColumnSet("name", "primaryentity", "statecode", "clientdata"),
            query => query.Criteria.AddCondition("category", ConditionOperator.Equal, 5),
            cancellationToken);

        return entities
            .Select(e =>
            {
                var (definition, truncated) = CapDefinition(e.GetAttributeValue<string>("clientdata"));
                return new MetadataFlowSnapshot(
                    e.Id,
                    e.GetAttributeValue<string>("name") ?? string.Empty,
                    e.GetAttributeValue<string>("primaryentity"),
                    e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("statecode")?.Value == 1 ? "activated" : "draft",
                    definition,
                    truncated);
            })
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ThenBy(f => f.Id)
            .ToList();
    }

    public async Task<Guid> GetTableMetadataIdAsync(
        string tableLogicalName, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        try
        {
            var response = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await Retry.ExecuteAsync(
                async ct => await client.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                {
                    LogicalName = tableLogicalName,
                    EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity,
                    RetrieveAsIfPublished = true,
                }, ct), cancellationToken);

            return response.EntityMetadata.MetadataId
                ?? throw new DataverseGatewayException($"Table '{tableLogicalName}' has no metadata id.");
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not read the metadata id of '{tableLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<MetadataBusinessRuleSnapshot>> ListBusinessRulesSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        // Meme table que les flux, autre categorie : 2 = business rule, 5 = flux moderne. On demande
        // ici `clientdata` — la logique de la regle — parce que sans elle on saurait qu'une regle
        // existe sans jamais savoir quelle colonne elle touche, ce qui ne repond a aucune question
        // de diagnostic.
        var entities = await QueryAllAsync(
            "workflow",
            new ColumnSet("name", "primaryentity", "statecode", "scope", "formid", "clientdata"),
            query => query.Criteria.AddCondition("category", ConditionOperator.Equal, 2),
            cancellationToken);

        return entities
            .Select(e =>
            {
                var (logic, truncated) = CapDefinition(e.GetAttributeValue<string>("clientdata"));
                return new MetadataBusinessRuleSnapshot(
                    e.Id,
                    e.GetAttributeValue<string>("name") ?? string.Empty,
                    e.GetAttributeValue<string>("primaryentity"),
                    e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("statecode")?.Value == 1 ? "activated" : "draft",
                    DescribeScope(e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("scope")?.Value),
                    // C'est `formid`, PAS `scope`, qui dit « toute la table » ou « ce formulaire-la » :
                    // `scope` porte la portee organisationnelle (utilisateur, unite commerciale...).
                    // Un champ rempli en vue mais vide sur un ecran ne peut venir que d'une regle
                    // liee a CET ecran — sans lui, le diagnostic partirait dans la mauvaise direction.
                    e.GetAttributeValue<Guid?>("formid"),
                    logic,
                    truncated);
            })
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .ThenBy(r => r.Id)
            .ToList();

        // Valeurs documentees de `workflow_scope`. Une valeur inconnue est rendue telle quelle
        // plutot que rabattue sur une etiquette plausible : mieux vaut « scope:7 » qu'une portee
        // inventee sur laquelle quelqu'un fonderait une conclusion.
        static string DescribeScope(int? scope) => scope switch
        {
            1 => "user",
            2 => "businessunit",
            3 => "parentchildbusinessunit",
            4 => "organization",
            null => "unknown",
            _ => $"scope:{scope}",
        };
    }

    /// <summary>Budget par definition indexee, en caracteres.</summary>
    /// <remarks>
    /// La recherche de la base de connaissance calcule `to_tsvector` **par ligne, a chaque requete**.
    /// PostgreSQL refuse au-dela de 1 048 575 octets : « string is too long for tsvector » (verifie
    /// le 29/07/2026 sur l'instance locale). Ce n'est donc pas la ligne trop grosse qui echouerait,
    /// c'est **toute la recherche**, tous types de composants confondus — un seul flux volumineux
    /// chez un client rendrait l'index inutilisable. On plafonne donc tres en dessous, et on le DIT.
    /// </remarks>
    private const int DefinitionBudget = 128 * 1024;

    private static (string? Text, bool Truncated) CapDefinition(string? definition)
    {
        if (string.IsNullOrEmpty(definition) || definition.Length <= DefinitionBudget)
        {
            return (definition, false);
        }

        return (definition[..DefinitionBudget], true);
    }

    private async Task<List<Microsoft.Xrm.Sdk.Entity>> QueryAllAsync(
        string entityName,
        ColumnSet columns,
        Action<QueryExpression>? configure,
        CancellationToken cancellationToken)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var query = new QueryExpression(entityName)
        {
            ColumnSet = columns,
            PageInfo = new Microsoft.Xrm.Sdk.Query.PagingInfo { PageNumber = 1, Count = 500 },
        };
        configure?.Invoke(query);

        var all = new List<Microsoft.Xrm.Sdk.Entity>();
        try
        {
            while (true)
            {
                var page = await Retry.ExecuteAsync(
                    async ct => await client.RetrieveMultipleAsync(query, ct), cancellationToken);
                all.AddRange(page.Entities);
                if (!page.MoreRecords)
                {
                    return all;
                }

                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
        }
        catch (Exception ex) when (ex is not DataverseGatewayException and not OperationCanceledException)
        {
            throw new DataverseGatewayException($"Could not query '{entityName}': {ex.Message}", ex);
        }
    }

    private static void EnsureUnmanaged(bool? isManaged, string kind, string name)
    {
        if (isManaged == true)
        {
            throw new DataverseGatewayException(
                $"The {kind} '{name}' is managed and cannot be modified (customize via unmanaged layers only).");
        }
    }

    private static Microsoft.Xrm.Sdk.Metadata.AttributeMetadata BuildAttribute(DataverseColumnSpec spec)
    {
        var requiredLevel = new Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty(
            spec.Required
                ? Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel.ApplicationRequired
                : Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel.None);

        Microsoft.Xrm.Sdk.Metadata.AttributeMetadata attribute = spec.Type.ToLowerInvariant() switch
        {
            "text" => new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata { MaxLength = spec.MaxLength ?? 100 },
            "multiline" => new Microsoft.Xrm.Sdk.Metadata.MemoAttributeMetadata { MaxLength = spec.MaxLength ?? 2000 },
            "integer" => new Microsoft.Xrm.Sdk.Metadata.IntegerAttributeMetadata(),
            "decimal" => new Microsoft.Xrm.Sdk.Metadata.DecimalAttributeMetadata { Precision = 2 },

            // #122. Deux choses a savoir, et elles ne se devinent pas.
            //
            // `PrecisionSource = 1` = precision DE LA DEVISE, et non un nombre fixe. C'est le seul
            // choix correct pour un montant : le yen n'a pas de decimale, l'euro en a deux. Figer 2
            // afficherait « 1000,00 » sur un montant en yens. La propriete `Precision` est alors
            // ignoree ; on la renseigne quand meme, elle sert de repli lisible.
            //
            // La plateforme ajoute d'elle-meme, a la TABLE, `transactioncurrencyid` et
            // `exchangerate` a la premiere colonne monetaire — plus une colonne `_base` par montant.
            // Sur la table d'un CLIENT, ce sont donc des colonnes systeme qui apparaissent sans
            // qu'on les ait demandees : le dire vaut mieux que le laisser decouvrir en recette.
            "currency" => new Microsoft.Xrm.Sdk.Metadata.MoneyAttributeMetadata
            {
                PrecisionSource = 1,
                Precision = 2,
            },
            "datetime" => new Microsoft.Xrm.Sdk.Metadata.DateTimeAttributeMetadata
            {
                Format = Microsoft.Xrm.Sdk.Metadata.DateTimeFormat.DateAndTime,
            },
            "date" => new Microsoft.Xrm.Sdk.Metadata.DateTimeAttributeMetadata
            {
                Format = Microsoft.Xrm.Sdk.Metadata.DateTimeFormat.DateOnly,
            },
            "boolean" => new Microsoft.Xrm.Sdk.Metadata.BooleanAttributeMetadata(
                new Microsoft.Xrm.Sdk.Metadata.BooleanOptionSetMetadata(
                    new Microsoft.Xrm.Sdk.Metadata.OptionMetadata(new Microsoft.Xrm.Sdk.Label("Yes", 1033), 1),
                    new Microsoft.Xrm.Sdk.Metadata.OptionMetadata(new Microsoft.Xrm.Sdk.Label("No", 1033), 0))),
            "choice" => new Microsoft.Xrm.Sdk.Metadata.PicklistAttributeMetadata
            {
                OptionSet = new Microsoft.Xrm.Sdk.Metadata.OptionSetMetadata
                {
                    IsGlobal = true,
                    Name = spec.GlobalOptionSetName
                        ?? throw new ArgumentException("A 'choice' column requires globalOptionSet.", nameof(spec)),
                },
            },
            _ => throw new ArgumentException($"Unsupported column type '{spec.Type}'.", nameof(spec)),
        };

        attribute.SchemaName = spec.SchemaName;
        attribute.DisplayName = new Microsoft.Xrm.Sdk.Label(spec.DisplayName, 1033);
        attribute.Description = spec.Description is null ? null : new Microsoft.Xrm.Sdk.Label(spec.Description, 1033);
        attribute.RequiredLevel = requiredLevel;
        return attribute;
    }

    private async Task<ServiceClient> GetConnectedClientAsync(CancellationToken cancellationToken)
    {
        if (_client is { IsReady: true })
        {
            return _client;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_client is { IsReady: true })
            {
                return _client;
            }

            // Proposition #33 : le secret se résout **ici**, au point d'usage, de façon asynchrone.
            // C'est la seule méthode qui en a besoin, elle est déjà asynchrone et sérialisée par le
            // sémaphore — donc une seule résolution par connexion, sans bloquer de thread du pool.
            var options = await ResolveSecretAsync(_options, cancellationToken);

            string connectionString;
            try
            {
                connectionString = DataverseConnectionStringBuilder.Build(options);
            }
            catch (ArgumentException ex)
            {
                throw new DataverseGatewayException($"Dataverse connection is misconfigured: {ex.Message}", ex);
            }

            ServiceClient client;
            try
            {
                client = new ServiceClient(connectionString);
            }
            catch (Exception ex)
            {
                // ServiceClient enveloppe l'erreur réelle (jeton Entra refusé, app user absent, URL
                // injoignable…) dans un message générique « Failed to connect to Dataverse » ; on
                // déroule la chaîne d'exceptions pour rendre la cause actionnable à l'onboarding.
                throw new DataverseGatewayException(
                    $"Could not connect to Dataverse environment '{_options.Url}' ({_options.AuthMode}): {Flatten(ex)}", ex);
            }

            if (!client.IsReady)
            {
                var detail = client.LastError;
                client.Dispose();
                throw new DataverseGatewayException(
                    $"Dataverse environment '{_options.Url}' refused the connection ({_options.AuthMode}): {detail}",
                    null);
            }

            _client = client;
            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// F-701 : cette passerelle est mise en cache (singleton <see cref="DataverseGatewayCache"/>) et
    /// résolue en <c>scoped</c> à chaque requête. Sans ce drapeau, la DI disposerait la connexion
    /// partagée à la fin de la première requête et toutes les suivantes lèveraient
    /// <see cref="ObjectDisposedException"/>. Le cache met <c>Shared = true</c> et se charge seul de
    /// la vraie libération, au shutdown de l'application (<see cref="DisposeShared"/>).
    /// </summary>
    internal bool Shared { get; set; }

    public void Dispose()
    {
        if (Shared)
        {
            return; // possédée par le cache : ne pas fermer la connexion en fin de requête
        }

        _client?.Dispose();
        _gate.Dispose();
    }

    /// <summary>Libération réelle, réservée au cache propriétaire (au shutdown).</summary>
    internal void DisposeShared()
    {
        _client?.Dispose();
        _gate.Dispose();
    }

    /// <summary>Déroule la chaîne d'exceptions internes en un message unique, cause première comprise.</summary>
    private static string Flatten(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message.Trim();
            if (message.Length > 0 && (messages.Count == 0 || messages[^1] != message))
            {
                messages.Add(message);
            }
        }

        return string.Join(" -> ", messages);
    }
}
