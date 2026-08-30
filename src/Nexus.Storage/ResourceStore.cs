namespace Nexus.Storage;

using Microsoft.Data.Sqlite;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Text;

/// <summary>Persistent local store for URL/resource collections.</summary>
public interface IResourceStore
{
    /// <summary>Returns every collection in sidebar order.</summary>
    Task<IReadOnlyList<ResourceCollection>> GetCollectionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates a collection and returns the persisted row.</summary>
    Task<ResourceCollection> CreateCollectionAsync(
        string name, string? description = null, CancellationToken cancellationToken = default);

    /// <summary>Updates collection name, description, order, pinned state and icon.</summary>
    Task UpdateCollectionAsync(ResourceCollection collection, CancellationToken cancellationToken = default);

    /// <summary>Deletes a collection, optionally deleting its contained resources.</summary>
    Task DeleteCollectionAsync(long collectionId, bool deleteResources, CancellationToken cancellationToken = default);

    /// <summary>Returns saved resources, optionally scoped to one collection.</summary>
    Task<IReadOnlyList<SavedResource>> GetResourcesAsync(
        long? collectionId = null,
        string? filter = null,
        ResourceSort sort = ResourceSort.Manual,
        CancellationToken cancellationToken = default);

    /// <summary>Searches saved resources with the same parsed query shape as other providers.</summary>
    Task<IReadOnlyList<SavedResource>> SearchResourcesAsync(
        SearchQuery query, int limit, CancellationToken cancellationToken = default);

    /// <summary>Saves a resource into a collection, handling duplicate normalized URLs.</summary>
    Task<ResourceSaveResult> SaveResourceAsync(
        long collectionId,
        SavedResource resource,
        bool allowDuplicate = false,
        CancellationToken cancellationToken = default);

    /// <summary>Updates a saved resource's editable fields.</summary>
    Task UpdateResourceAsync(SavedResource resource, CancellationToken cancellationToken = default);

    /// <summary>Deletes a saved resource everywhere.</summary>
    Task DeleteResourceAsync(long resourceId, CancellationToken cancellationToken = default);

    /// <summary>Removes a resource only from one collection.</summary>
    Task RemoveResourceFromCollectionAsync(
        long collectionId, long resourceId, CancellationToken cancellationToken = default);

    /// <summary>Moves a resource between collections.</summary>
    Task MoveResourceAsync(
        long resourceId, long fromCollectionId, long toCollectionId, CancellationToken cancellationToken = default);

    /// <summary>Adds an existing resource to another collection.</summary>
    Task CopyResourceAsync(
        long resourceId, long toCollectionId, CancellationToken cancellationToken = default);

    /// <summary>Records that a saved resource was opened.</summary>
    Task RecordOpenAsync(long resourceId, CancellationToken cancellationToken = default);

    /// <summary>All known tags, for autocomplete/filter UIs.</summary>
    Task<IReadOnlyList<string>> GetTagsAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds resources sharing a normalized URL/path.</summary>
    Task<IReadOnlyList<SavedResource>> FindByNormalizedUrlAsync(
        string normalizedUrl, CancellationToken cancellationToken = default);
}

/// <summary>SQLite implementation of <see cref="IResourceStore"/>.</summary>
public sealed class SqliteResourceStore : IResourceStore
{
    private readonly NexusDatabase _database;

    /// <summary>Creates the store.</summary>
    public SqliteResourceStore(NexusDatabase database) => _database = database;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ResourceCollection>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, description, created_utc, updated_utc, sort_order, is_pinned, icon_key
            FROM resource_collections
            ORDER BY is_pinned DESC, sort_order ASC, name ASC;
            """;

        var results = new List<ResourceCollection>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadCollection(reader));
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<ResourceCollection> CreateCollectionAsync(
        string name, string? description = null, CancellationToken cancellationToken = default)
    {
        var trimmed = NormalizeCollectionName(name);
        var now = DateTimeOffset.UtcNow;
        long id;

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO resource_collections
                    (name, description, created_utc, updated_utc, sort_order, is_pinned, icon_key)
                VALUES (
                    $name, $description, $now, $now,
                    COALESCE((SELECT MAX(sort_order) + 1 FROM resource_collections), 0),
                    0, NULL)
                ON CONFLICT(name) DO UPDATE SET
                    updated_utc = excluded.updated_utc
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$name", trimmed);
            command.Parameters.AddWithValue("$description", description?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        finally
        {
            _database.WriteGate.Release();
        }

        return new ResourceCollection
        {
            Id = id,
            Name = trimmed,
            Description = description?.Trim() ?? string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <inheritdoc />
    public async Task UpdateCollectionAsync(ResourceCollection collection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(collection);
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE resource_collections
                SET name = $name,
                    description = $description,
                    updated_utc = $updated,
                    sort_order = $sort,
                    is_pinned = $pinned,
                    icon_key = $icon
                WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", collection.Id);
            command.Parameters.AddWithValue("$name", NormalizeCollectionName(collection.Name));
            command.Parameters.AddWithValue("$description", collection.Description?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$sort", collection.SortOrder);
            command.Parameters.AddWithValue("$pinned", collection.IsPinned ? 1 : 0);
            command.Parameters.AddWithValue("$icon", (object?)collection.IconKey ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteCollectionAsync(
        long collectionId, bool deleteResources, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            if (deleteResources)
            {
                await using var deleteResourcesCommand = connection.CreateCommand();
                deleteResourcesCommand.Transaction = transaction;
                deleteResourcesCommand.CommandText = """
                    DELETE FROM saved_resources
                    WHERE id IN (
                        SELECT resource_id FROM resource_collection_items WHERE collection_id = $collection
                    );
                    """;
                deleteResourcesCommand.Parameters.AddWithValue("$collection", collectionId);
                await deleteResourcesCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var deleteCollection = connection.CreateCommand();
            deleteCollection.Transaction = transaction;
            deleteCollection.CommandText = "DELETE FROM resource_collections WHERE id = $collection;";
            deleteCollection.Parameters.AddWithValue("$collection", collectionId);
            await deleteCollection.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SavedResource>> GetResourcesAsync(
        long? collectionId = null,
        string? filter = null,
        ResourceSort sort = ResourceSort.Manual,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
                r.id, r.title, r.url, r.normalized_url, r.domain, r.description,
                r.resource_type, r.format, r.access,
                r.original_source, r.original_provider_id, r.original_result_id,
                r.created_utc, r.updated_utc, r.last_opened_utc, r.is_favorite,
                r.custom_icon, r.thumbnail_ref,
                GROUP_CONCAT(DISTINCT c.name) AS collections,
                GROUP_CONCAT(DISTINCT t.tag) AS tags
            FROM saved_resources r
            LEFT JOIN resource_collection_items i ON i.resource_id = r.id
            LEFT JOIN resource_collections c ON c.id = i.collection_id
            LEFT JOIN resource_tags t ON t.resource_id = r.id
            WHERE ($collection IS NULL OR EXISTS (
                    SELECT 1 FROM resource_collection_items scoped
                    WHERE scoped.resource_id = r.id AND scoped.collection_id = $collection
                ))
              AND ($filter = ''
                   OR r.title LIKE $like ESCAPE '\'
                   OR r.url LIKE $like ESCAPE '\'
                   OR r.normalized_url LIKE $like ESCAPE '\'
                   OR r.domain LIKE $like ESCAPE '\'
                   OR r.description LIKE $like ESCAPE '\'
                   OR EXISTS (
                        SELECT 1 FROM resource_tags ft
                        WHERE ft.resource_id = r.id AND ft.tag LIKE $like ESCAPE '\'
                   )
                   OR EXISTS (
                        SELECT 1 FROM resource_collection_items fi
                        JOIN resource_collections fc ON fc.id = fi.collection_id
                        WHERE fi.resource_id = r.id AND fc.name LIKE $like ESCAPE '\'
                   ))
            GROUP BY r.id
            ORDER BY {BuildResourceOrder(sort, collectionId)}
            LIMIT 1000;
            """;
        command.Parameters.AddWithValue("$collection", (object?)collectionId ?? DBNull.Value);
        var text = filter?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$filter", text);
        command.Parameters.AddWithValue("$like", "%" + IndexQueryBuilder.EscapeLike(text) + "%");

        var resources = await ReadResourcesAsync(command, collectionId, cancellationToken);
        await LoadMetadataAsync(connection, resources, cancellationToken);
        return resources;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SavedResource>> SearchResourcesAsync(
        SearchQuery query, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.IsEmpty)
        {
            return [];
        }

        var resources = await GetResourcesAsync(null, null, ResourceSort.RecentlyAdded, cancellationToken);
        var matches = resources
            .Where(resource => Matches(resource, query))
            .Select(resource => (Resource: resource, Score: Score(resource, query)))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Resource.IsFavorite)
            .ThenByDescending(x => x.Resource.CreatedAt)
            .Take(Math.Max(1, limit))
            .Select(x => x.Resource)
            .ToList();

        return matches;
    }

    /// <inheritdoc />
    public async Task<ResourceSaveResult> SaveResourceAsync(
        long collectionId,
        SavedResource resource,
        bool allowDuplicate = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (collectionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(collectionId));
        }

        var prepared = PrepareForWrite(resource);
        var now = DateTimeOffset.UtcNow;
        long savedId = 0;
        var outcome = ResourceSaveOutcome.Created;

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            if (!allowDuplicate)
            {
                var existingId = await FindExistingIdAsync(connection, transaction, prepared.NormalizedUrl, cancellationToken);
                if (existingId is { } id)
                {
                    savedId = id;
                    var added = await AddToCollectionAsync(
                        connection, transaction, collectionId, savedId, now, cancellationToken);
                    await MergeTagsAsync(connection, transaction, savedId, prepared.Tags, cancellationToken);
                    outcome = added
                        ? ResourceSaveOutcome.ExistingAddedToCollection
                        : ResourceSaveOutcome.AlreadyInCollection;
                    await transaction.CommitAsync(cancellationToken);
                    return new ResourceSaveResult(
                        (await GetResourceAfterWriteAsync(savedId, collectionId, cancellationToken)) ?? prepared,
                        outcome);
                }
            }

            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO saved_resources (
                        title, url, normalized_url, domain, description,
                        resource_type, format, access,
                        original_source, original_provider_id, original_result_id,
                        created_utc, updated_utc, last_opened_utc, is_favorite,
                        custom_icon, thumbnail_ref)
                    VALUES (
                        $title, $url, $normalized, $domain, $description,
                        $type, $format, $access,
                        $source, $provider, $result,
                        $created, $updated, $opened, $favorite,
                        $icon, $thumbnail)
                    RETURNING id;
                    """;
                BindResource(insert, prepared, now, includeId: false);
                savedId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }

            await AddToCollectionAsync(connection, transaction, collectionId, savedId, now, cancellationToken);
            await ReplaceTagsAsync(connection, transaction, savedId, prepared.Tags, cancellationToken);
            await ReplaceMetadataAsync(connection, transaction, savedId, prepared.Metadata, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }

        return new ResourceSaveResult(
            (await GetResourceAfterWriteAsync(savedId, collectionId, cancellationToken)) ?? prepared,
            outcome);
    }

    /// <inheritdoc />
    public async Task UpdateResourceAsync(SavedResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var prepared = PrepareForWrite(resource);

        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE saved_resources
                    SET title = $title,
                        url = $url,
                        normalized_url = $normalized,
                        domain = $domain,
                        description = $description,
                        resource_type = $type,
                        format = $format,
                        access = $access,
                        original_source = $source,
                        original_provider_id = $provider,
                        original_result_id = $result,
                        updated_utc = $updated,
                        last_opened_utc = $opened,
                        is_favorite = $favorite,
                        custom_icon = $icon,
                        thumbnail_ref = $thumbnail
                    WHERE id = $id;
                    """;
                BindResource(update, prepared, DateTimeOffset.UtcNow, includeId: true);
                update.Parameters.AddWithValue("$id", resource.Id);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await ReplaceTagsAsync(connection, transaction, resource.Id, prepared.Tags, cancellationToken);
            await ReplaceMetadataAsync(connection, transaction, resource.Id, prepared.Metadata, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteResourceAsync(long resourceId, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync("DELETE FROM saved_resources WHERE id = $id;", [("$id", resourceId)], cancellationToken);

    /// <inheritdoc />
    public async Task RemoveResourceFromCollectionAsync(
        long collectionId, long resourceId, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync(
            "DELETE FROM resource_collection_items WHERE collection_id = $collection AND resource_id = $resource;",
            [("$collection", collectionId), ("$resource", resourceId)],
            cancellationToken);

    /// <inheritdoc />
    public async Task MoveResourceAsync(
        long resourceId, long fromCollectionId, long toCollectionId, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var remove = connection.CreateCommand())
            {
                remove.Transaction = transaction;
                remove.CommandText = """
                    DELETE FROM resource_collection_items
                    WHERE collection_id = $from AND resource_id = $resource;
                    """;
                remove.Parameters.AddWithValue("$from", fromCollectionId);
                remove.Parameters.AddWithValue("$resource", resourceId);
                await remove.ExecuteNonQueryAsync(cancellationToken);
            }

            await AddToCollectionAsync(connection, transaction, toCollectionId, resourceId, DateTimeOffset.UtcNow, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task CopyResourceAsync(long resourceId, long toCollectionId, CancellationToken cancellationToken = default)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await AddToCollectionAsync(connection, transaction, toCollectionId, resourceId, DateTimeOffset.UtcNow, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RecordOpenAsync(long resourceId, CancellationToken cancellationToken = default) =>
        await ExecuteWriteAsync(
            "UPDATE saved_resources SET last_opened_utc = $now WHERE id = $id;",
            [("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$id", resourceId)],
            cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetTagsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT tag FROM resource_tags ORDER BY tag;";
        var tags = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tags.Add(reader.GetString(0));
        }

        return tags;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SavedResource>> FindByNormalizedUrlAsync(
        string normalizedUrl, CancellationToken cancellationToken = default)
    {
        var resources = await GetResourcesAsync(null, null, ResourceSort.RecentlyAdded, cancellationToken);
        return [.. resources.Where(r => string.Equals(r.NormalizedUrl, normalizedUrl, StringComparison.OrdinalIgnoreCase))];
    }

    private async Task<SavedResource?> GetResourceAfterWriteAsync(
        long resourceId, long collectionId, CancellationToken cancellationToken)
    {
        var resources = await GetResourcesAsync(collectionId, null, ResourceSort.Manual, cancellationToken);
        return resources.FirstOrDefault(r => r.Id == resourceId);
    }

    private static ResourceCollection ReadCollection(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Name = reader.GetString(1),
        Description = reader.GetString(2),
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
        UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
        SortOrder = (int)reader.GetInt64(5),
        IsPinned = reader.GetInt64(6) != 0,
        IconKey = reader.IsDBNull(7) ? null : reader.GetString(7),
    };

    private static async Task<List<SavedResource>> ReadResourcesAsync(
        SqliteCommand command, long? collectionContext, CancellationToken cancellationToken)
    {
        var results = new List<SavedResource>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SavedResource
            {
                Id = reader.GetInt64(0),
                CollectionId = collectionContext,
                Title = reader.GetString(1),
                Url = reader.GetString(2),
                NormalizedUrl = reader.GetString(3),
                Domain = reader.GetString(4),
                Description = reader.GetString(5),
                ResourceType = (ResourceType)reader.GetInt64(6),
                Format = (ResourceFormat)reader.GetInt64(7),
                Access = (ResourceAccess)reader.GetInt64(8),
                OriginalSource = reader.IsDBNull(9) ? null : reader.GetString(9),
                OriginalProviderId = reader.IsDBNull(10) ? null : reader.GetString(10),
                OriginalResultId = reader.IsDBNull(11) ? null : reader.GetString(11),
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(12)),
                UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(13)),
                LastOpenedAt = reader.IsDBNull(14) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(14)),
                IsFavorite = reader.GetInt64(15) != 0,
                CustomIcon = reader.IsDBNull(16) ? null : reader.GetString(16),
                ThumbnailRef = reader.IsDBNull(17) ? null : reader.GetString(17),
                CollectionNames = SplitCsv(reader.IsDBNull(18) ? null : reader.GetString(18)),
                Tags = SplitCsv(reader.IsDBNull(19) ? null : reader.GetString(19)),
            });
        }

        return results;
    }

    private static async Task LoadMetadataAsync(
        SqliteConnection connection, IReadOnlyList<SavedResource> resources, CancellationToken cancellationToken)
    {
        if (resources.Count == 0)
        {
            return;
        }

        var ids = resources.Select((r, i) => (r.Id, Name: "$id" + i)).ToList();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT resource_id, key, value
            FROM resource_metadata
            WHERE resource_id IN ({string.Join(", ", ids.Select(i => i.Name))});
            """;
        foreach (var (id, name) in ids)
        {
            command.Parameters.AddWithValue(name, id);
        }

        var byId = resources.ToDictionary(r => r.Id);
        var metadata = resources.ToDictionary(
            r => r.Id,
            _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            if (metadata.TryGetValue(id, out var map))
            {
                map[reader.GetString(1)] = reader.GetString(2);
            }
        }

        foreach (var (id, map) in metadata)
        {
            if (byId.TryGetValue(id, out var resource))
            {
                resource.Metadata = map;
            }
        }
    }

    private static SavedResource PrepareForWrite(SavedResource resource)
    {
        var url = resource.Url.Trim();
        if (url.Length == 0)
        {
            throw new ArgumentException("Resource URL is required.", nameof(resource));
        }

        var normalized = string.IsNullOrWhiteSpace(resource.NormalizedUrl)
            ? ResourceUrlNormalizer.Normalize(url)
            : ResourceUrlNormalizer.Normalize(resource.NormalizedUrl);
        var title = string.IsNullOrWhiteSpace(resource.Title)
            ? ResourceUrlNormalizer.DeriveTitle(url)
            : resource.Title.Trim();

        var prepared = new SavedResource
        {
            Id = resource.Id,
            CollectionId = resource.CollectionId,
            Title = title,
            Url = url,
            NormalizedUrl = normalized,
            Domain = ResourceUrlNormalizer.Domain(url),
            Description = resource.Description?.Trim() ?? string.Empty,
            Tags = NormalizeTags(resource.Tags),
            ResourceType = resource.ResourceType,
            Format = resource.Format,
            Access = resource.Access,
            OriginalSource = Clean(resource.OriginalSource),
            OriginalProviderId = Clean(resource.OriginalProviderId),
            OriginalResultId = Clean(resource.OriginalResultId),
            CreatedAt = resource.CreatedAt == default ? DateTimeOffset.UtcNow : resource.CreatedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
            LastOpenedAt = resource.LastOpenedAt,
            IsFavorite = resource.IsFavorite,
            CustomIcon = Clean(resource.CustomIcon),
            ThumbnailRef = Clean(resource.ThumbnailRef),
            Metadata = resource.Metadata,
        };

        var classification = ResourceClassifier.Classify(ToClassificationResult(prepared));
        if (prepared.ResourceType is ResourceType.Unknown)
        {
            prepared.ResourceType = classification.Type;
        }

        if (prepared.Format is ResourceFormat.Unknown)
        {
            prepared.Format = classification.Format;
        }

        if (prepared.Access is ResourceAccess.Unknown)
        {
            prepared.Access = classification.Access;
        }

        return prepared;
    }

    private static SearchResult ToClassificationResult(SavedResource resource)
    {
        var isWeb = Uri.TryCreate(resource.Url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        var kind = isWeb ? ResultKind.WebPage : FileKindMap.FromFileName(resource.Url);
        var metadata = new Dictionary<string, string>(resource.Metadata, StringComparer.OrdinalIgnoreCase);
        if (resource.ResourceType is not ResourceType.Unknown)
        {
            metadata[ResultMetadataKeys.ResourceType] = ResourceClassifier.TypeLabel(resource.ResourceType);
        }

        if (resource.Format is not ResourceFormat.Unknown)
        {
            metadata[ResultMetadataKeys.ResourceFormat] = ResourceClassifier.FormatLabel(resource.Format);
        }

        if (resource.Access is not ResourceAccess.Unknown)
        {
            metadata[ResultMetadataKeys.ResourceAccess] = ResourceClassifier.AccessLabel(resource.Access);
        }

        return new SearchResult
        {
            Id = "resource:classification",
            SourceId = resource.OriginalSource ?? "saved",
            SourceName = resource.OriginalSource ?? "Saved",
            Title = resource.Title,
            Subtitle = resource.Domain,
            Snippet = resource.Description,
            Kind = kind,
            Location = resource.Url,
            Extension = FileKindMap.NormalizeExtension(resource.Url) is { Length: > 0 } ext ? ext : null,
            Metadata = metadata,
        };
    }

    private static void BindResource(SqliteCommand command, SavedResource resource, DateTimeOffset now, bool includeId)
    {
        command.Parameters.AddWithValue("$title", resource.Title);
        command.Parameters.AddWithValue("$url", resource.Url);
        command.Parameters.AddWithValue("$normalized", resource.NormalizedUrl);
        command.Parameters.AddWithValue("$domain", resource.Domain);
        command.Parameters.AddWithValue("$description", resource.Description);
        command.Parameters.AddWithValue("$type", (int)resource.ResourceType);
        command.Parameters.AddWithValue("$format", (int)resource.Format);
        command.Parameters.AddWithValue("$access", (int)resource.Access);
        command.Parameters.AddWithValue("$source", (object?)resource.OriginalSource ?? DBNull.Value);
        command.Parameters.AddWithValue("$provider", (object?)resource.OriginalProviderId ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", (object?)resource.OriginalResultId ?? DBNull.Value);
        if (!includeId)
        {
            command.Parameters.AddWithValue("$created", (resource.CreatedAt == default ? now : resource.CreatedAt).ToUnixTimeMilliseconds());
        }

        command.Parameters.AddWithValue("$updated", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$opened", (object?)resource.LastOpenedAt?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        command.Parameters.AddWithValue("$favorite", resource.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$icon", (object?)resource.CustomIcon ?? DBNull.Value);
        command.Parameters.AddWithValue("$thumbnail", (object?)resource.ThumbnailRef ?? DBNull.Value);
    }

    private static async Task<long?> FindExistingIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string normalizedUrl,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id FROM saved_resources
            WHERE normalized_url = $normalized
            ORDER BY created_utc ASC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$normalized", normalizedUrl);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long id ? id : null;
    }

    private static async Task<bool> AddToCollectionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long collectionId,
        long resourceId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO resource_collection_items
                (collection_id, resource_id, sort_order, created_utc)
            VALUES (
                $collection, $resource,
                COALESCE((
                    SELECT MAX(sort_order) + 1
                    FROM resource_collection_items
                    WHERE collection_id = $collection
                ), 0),
                $now);
            """;
        command.Parameters.AddWithValue("$collection", collectionId);
        command.Parameters.AddWithValue("$resource", resourceId);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task MergeTagsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long resourceId,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        if (tags.Count == 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT OR IGNORE INTO resource_tags (resource_id, tag) VALUES ($id, $tag);";
        var idParam = insert.Parameters.Add("$id", SqliteType.Integer);
        var tagParam = insert.Parameters.Add("$tag", SqliteType.Text);

        foreach (var tag in tags)
        {
            idParam.Value = resourceId;
            tagParam.Value = tag;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task ReplaceTagsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long resourceId,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM resource_tags WHERE resource_id = $id;";
            delete.Parameters.AddWithValue("$id", resourceId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await MergeTagsAsync(connection, transaction, resourceId, tags, cancellationToken);
    }

    private static async Task ReplaceMetadataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long resourceId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM resource_metadata WHERE resource_id = $id;";
            delete.Parameters.AddWithValue("$id", resourceId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        if (metadata.Count == 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR REPLACE INTO resource_metadata (resource_id, key, value)
            VALUES ($id, $key, $value);
            """;
        var idParam = insert.Parameters.Add("$id", SqliteType.Integer);
        var keyParam = insert.Parameters.Add("$key", SqliteType.Text);
        var valueParam = insert.Parameters.Add("$value", SqliteType.Text);

        foreach (var (key, value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            idParam.Value = resourceId;
            keyParam.Value = key.Trim();
            valueParam.Value = value.Trim();
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task ExecuteWriteAsync(
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        await _database.WriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _database.WriteGate.Release();
        }
    }

    private static bool Matches(SavedResource resource, SearchQuery query)
    {
        if (query.ResourceFormats.Count > 0 && !query.ResourceFormats.Contains(resource.Format))
        {
            return false;
        }

        if (query.ResourceTypes.Count > 0 && !query.ResourceTypes.Contains(resource.ResourceType))
        {
            return false;
        }

        if (query.ResourceAccesses.Count > 0 && !query.ResourceAccesses.Contains(resource.Access))
        {
            return false;
        }

        if (query.Extensions.Count > 0)
        {
            var extensions = ResourceClassifier.ExtensionsFor(resource.Format)
                .Concat([FileKindMap.NormalizeExtension(resource.Url)])
                .Where(e => e.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!query.Extensions.Any(extensions.Contains))
            {
                return false;
            }
        }

        var haystack = SearchableText(resource);
        foreach (var token in query.PositiveTokens)
        {
            var needle = token.Normalized;
            if (needle.Length > 0 && !haystack.Contains(needle, StringComparison.Ordinal))
            {
                return false;
            }
        }

        foreach (var token in query.NegatedTokens)
        {
            if (token.Normalized.Length > 0 && haystack.Contains(token.Normalized, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static double Score(SavedResource resource, SearchQuery query)
    {
        var haystack = SearchableText(resource);
        var score = resource.IsFavorite ? 0.15 : 0;

        if (query.PositiveTokens.Count == 0)
        {
            return 0.5 + score;
        }

        foreach (var token in query.PositiveTokens)
        {
            if (TextNormalizer.Normalize(resource.Title).Contains(token.Normalized, StringComparison.Ordinal))
            {
                score += 0.32;
            }
            else if (TextNormalizer.Normalize(resource.Domain).Contains(token.Normalized, StringComparison.Ordinal))
            {
                score += 0.22;
            }
            else if (haystack.Contains(token.Normalized, StringComparison.Ordinal))
            {
                score += 0.14;
            }
        }

        if (resource.CollectionNames.Count > 0)
        {
            score += 0.08;
        }

        return Math.Clamp(score, 0, 1);
    }

    private static string SearchableText(SavedResource resource) =>
        TextNormalizer.Normalize(string.Join(' ',
            resource.Title,
            resource.Url,
            resource.NormalizedUrl,
            resource.Domain,
            resource.Description,
            ResourceClassifier.TypeLabel(resource.ResourceType),
            ResourceClassifier.FormatLabel(resource.Format),
            ResourceClassifier.AccessLabel(resource.Access),
            string.Join(' ', resource.Tags),
            string.Join(' ', resource.CollectionNames),
            string.Join(' ', resource.Metadata.Values)));

    private static string BuildResourceOrder(ResourceSort sort, long? collectionId) => sort switch
    {
        ResourceSort.Name => "r.title COLLATE NOCASE ASC",
        ResourceSort.RecentlyAdded => "r.created_utc DESC",
        ResourceSort.RecentlyOpened => "r.last_opened_utc DESC NULLS LAST, r.created_utc DESC",
        ResourceSort.Type => "r.resource_type ASC, r.title COLLATE NOCASE ASC",
        ResourceSort.Domain => "r.domain COLLATE NOCASE ASC, r.title COLLATE NOCASE ASC",
        _ when collectionId is not null =>
            "(SELECT sort_order FROM resource_collection_items mi WHERE mi.collection_id = $collection AND mi.resource_id = r.id) ASC, r.title COLLATE NOCASE ASC",
        _ => "r.is_favorite DESC, r.created_utc DESC",
    };

    private static string NormalizeCollectionName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Collection name is required.", nameof(name));
        }

        return trimmed;
    }

    private static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null)
        {
            return [];
        }

        return [.. tags
            .SelectMany(tag => tag.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
            .Select(tag => tag.Trim().TrimStart('#').ToLowerInvariant())
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)];
    }

    private static IReadOnlyList<string> SplitCsv(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)];

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
