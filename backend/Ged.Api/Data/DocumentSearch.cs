using Ged.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Ged.Api.Data;

public static class DocumentSearch
{
    public static async Task InstallAsync(GedDbContext db)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            SELECT pg_advisory_xact_lock(496510431);
            ALTER TABLE "Documents" ADD COLUMN IF NOT EXISTS "OcrProvider" text;
            ALTER TABLE "Documents" ADD COLUMN IF NOT EXISTS "OcrEvidenceJson" jsonb NOT NULL DEFAULT '[]';
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE INDEX IF NOT EXISTS "IX_Documents_SearchVector" ON "Documents"
                USING gin (to_tsvector('portuguese', coalesce("FileName", '') || ' ' || coalesce("OcrText", '')));
            CREATE INDEX IF NOT EXISTS "IX_Documents_SearchTrigram" ON "Documents"
                USING gin ((coalesce("FileName", '') || ' ' || coalesce("OcrText", '')) gin_trgm_ops);
            CREATE INDEX IF NOT EXISTS "IX_Documents_ConfirmedPolicy" ON "Documents"
                USING gin (lower("ValuesJson" -> 'numero_apolice' ->> 'value') gin_trgm_ops)
                WHERE "Status" = 'Indexed';
            CREATE INDEX IF NOT EXISTS "IX_Documents_ConfirmedPlate" ON "Documents"
                USING gin (lower("ValuesJson" -> 'placa' ->> 'value') gin_trgm_ops)
                WHERE "Status" = 'Indexed';
            """);
        await transaction.CommitAsync();
    }

    private static string LiteralPattern(string value) =>
        "%" + value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";

    // Only these server-owned SQL fragments are composed into the query.
    // Literal JSON keys let PostgreSQL use its expression indexes.
    private static string FieldPredicate(string field) => field switch
    {
        "numero_apolice" => """lower(d."ValuesJson" -> 'numero_apolice' ->> 'value') LIKE lower(@field_pattern)""",
        "placa" => """lower(d."ValuesJson" -> 'placa' ->> 'value') LIKE lower(@field_pattern)""",
        _ => """lower(d."ValuesJson" -> @field_key ->> 'value') LIKE lower(@field_pattern)"""
    };

    private static NpgsqlParameter Parameter(string name, NpgsqlDbType type, object? value) =>
        new(name, type) { Value = value ?? DBNull.Value };

    private static NpgsqlParameter[] FieldParameters(string field, string value) =>
        field is "numero_apolice" or "placa"
            ? [Parameter("field_pattern", NpgsqlDbType.Text, LiteralPattern(value))]
            : [Parameter("field_pattern", NpgsqlDbType.Text, LiteralPattern(value)),
                Parameter("field_key", NpgsqlDbType.Text, field)];

    public static IQueryable<GedDocument> FilterConfirmed(GedDbContext db, Guid tenant, Guid type, string field, string value)
    {
        var sql = """
            SELECT d.* FROM "Documents" d
            WHERE d."TenantId" = @tenant AND d."DocumentTypeId" = @type
              AND d."Status" = 'Indexed' AND
            """ + " " + FieldPredicate(field);
        return db.Documents.FromSqlRaw(sql,
            [Parameter("tenant", NpgsqlDbType.Uuid, tenant), Parameter("type", NpgsqlDbType.Uuid, type),
                .. FieldParameters(field, value)]);
    }

    public static Task<List<GedDocument>> FindAsync(GedDbContext db, Guid tenant, Guid? batchId, Guid? typeId,
        string? field, string? value, string query, int offset, int limit, CancellationToken ct)
    {
        var fieldFilter = field is not null && value is not null;
        var predicate = fieldFilter ? """AND d."Status" = 'Indexed' AND""" + " " + FieldPredicate(field!) : "";
        var sql = """
            SELECT d.* FROM "Documents" d
            CROSS JOIN websearch_to_tsquery('portuguese', @query) AS search(terms)
            WHERE d."TenantId" = @tenant
              AND (@batch IS NULL OR d."BatchId" = @batch)
              AND (@type IS NULL OR d."DocumentTypeId" = @type)
              AND (
                to_tsvector('portuguese', coalesce(d."FileName", '') || ' ' || coalesce(d."OcrText", '')) @@ search.terms
                OR (coalesce(d."FileName", '') || ' ' || coalesce(d."OcrText", '')) ILIKE @literal
                OR @query <% (coalesce(d."FileName", '') || ' ' || coalesce(d."OcrText", ''))
              )
            """ + " " + predicate + " " + """
            ORDER BY (d."FileName" ILIKE @literal) DESC,
                ts_rank_cd(to_tsvector('portuguese', coalesce(d."FileName", '') || ' ' || coalesce(d."OcrText", '')), search.terms) DESC,
                word_similarity(@query, coalesce(d."FileName", '') || ' ' || coalesce(d."OcrText", '')) DESC,
                d."CreatedAt" DESC, d."Id" DESC
            LIMIT @limit OFFSET @offset
            """;
        return db.Documents.FromSqlRaw(sql, [Parameter("tenant", NpgsqlDbType.Uuid, tenant), Parameter("batch", NpgsqlDbType.Uuid, batchId),
                Parameter("type", NpgsqlDbType.Uuid, typeId), Parameter("query", NpgsqlDbType.Text, query),
                Parameter("literal", NpgsqlDbType.Text, LiteralPattern(query)), Parameter("limit", NpgsqlDbType.Integer, limit),
                Parameter("offset", NpgsqlDbType.Integer, offset), .. (fieldFilter ? FieldParameters(field!, value!) : [])])
            .AsNoTracking().ToListAsync(ct);
    }
}
