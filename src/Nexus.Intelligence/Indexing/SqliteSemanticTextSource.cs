namespace Nexus.Intelligence.Indexing;

using Microsoft.Data.Sqlite;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Intelligence.Models;
using Nexus.Storage;

/// <summary>Reads embeddable local text from the existing NEXUS index.</summary>
public sealed class SqliteSemanticTextSource : ISemanticTextSource
{
    private readonly NexusDatabase _database;

    /// <summary>Creates the source over the NEXUS database.</summary>
    public SqliteSemanticTextSource(NexusDatabase database) => _database = database;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SemanticTextCandidate>> GetCandidatesAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.location_id, f.path, f.directory, f.name, f.extension, f.kind,
                   f.is_directory, f.size_bytes, f.created_utc, f.modified_utc, f.indexed_utc,
                   f.project_id, f.state, f.fingerprint, f.file_identity, f.volume_serial,
                   COALESCE(NULLIF(files_fts.content, ''), '') AS content,
                   p.name AS project_name
            FROM files f
            LEFT JOIN files_fts ON files_fts.rowid = f.id
            LEFT JOIN projects p ON p.id = f.project_id
            WHERE f.is_directory = 0
              AND f.kind IN ($document, $data, $code, $audio, $video, $image)
              AND (
                    files_fts.content IS NOT NULL
                    AND length(trim(files_fts.content)) > 0
                  )
            ORDER BY f.indexed_utc DESC, f.id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$document", (int)ResultKind.Document);
        command.Parameters.AddWithValue("$data", (int)ResultKind.Data);
        command.Parameters.AddWithValue("$code", (int)ResultKind.Code);
        command.Parameters.AddWithValue("$audio", (int)ResultKind.Audio);
        command.Parameters.AddWithValue("$video", (int)ResultKind.Video);
        command.Parameters.AddWithValue("$image", (int)ResultKind.Image);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));

        var results = new List<SemanticTextCandidate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var file = ReadFile(reader);
            var content = reader.GetString(17);
            if (!ContainsUsefulText(content))
            {
                continue;
            }

            results.Add(new SemanticTextCandidate(
                file,
                content,
                ResolveContentType(file),
                file.Fingerprint,
                reader.IsDBNull(18) ? null : reader.GetString(18)));
        }

        return results;
    }

    private static bool ContainsUsefulText(string text)
    {
        var lettersOrDigits = 0;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                lettersOrDigits++;
                if (lettersOrDigits >= 24)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ResolveContentType(IndexedFile file) => file.Kind switch
    {
        ResultKind.Code => "code/" + (string.IsNullOrWhiteSpace(file.Extension) ? "text" : file.Extension),
        ResultKind.Document => "document/" + (string.IsNullOrWhiteSpace(file.Extension) ? "text" : file.Extension),
        ResultKind.Data => "data/" + (string.IsNullOrWhiteSpace(file.Extension) ? "text" : file.Extension),
        ResultKind.Image => "ocr/image",
        ResultKind.Video => "media/subtitle-or-ocr",
        ResultKind.Audio => "media/transcript",
        _ => "text/plain",
    };

    private static IndexedFile ReadFile(System.Data.Common.DbDataReader reader)
    {
        var name = reader.GetString(4);
        return new IndexedFile
        {
            Id = reader.GetInt64(0),
            LocationId = reader.GetInt64(1),
            Path = reader.GetString(2),
            Directory = reader.GetString(3),
            Name = name,
            NameWithoutExtension = Path.GetFileNameWithoutExtension(name),
            Extension = reader.GetString(5),
            Kind = (ResultKind)reader.GetInt64(6),
            IsDirectory = reader.GetInt64(7) != 0,
            SizeBytes = reader.GetInt64(8),
            CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
            ModifiedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
            IndexedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11)),
            ProjectId = reader.IsDBNull(12) ? null : reader.GetInt64(12),
            State = (IndexEntryState)reader.GetInt64(13),
            Fingerprint = reader.GetString(14),
            FileIdentity = reader.IsDBNull(15) ? null : reader.GetString(15),
            VolumeSerial = reader.IsDBNull(16) ? null : reader.GetString(16),
        };
    }
}
