using System.Diagnostics;
using Ged.Api.Data;
using Ged.Api.Domain;
using Microsoft.EntityFrameworkCore;

internal static class ConfirmedFieldBenchmark
{
    public static async Task<int> RunAsync()
    {
        var connection = Environment.GetEnvironmentVariable("GED_TEST_DATABASE");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Informe um banco de teste vazio em GED_TEST_DATABASE.");

        await using var db = new GedDbContext(new DbContextOptionsBuilder<GedDbContext>().UseNpgsql(connection).Options);
        if (!await db.Database.EnsureCreatedAsync())
            throw new InvalidOperationException("Use um banco descartável e vazio.");
        await DocumentSearch.InstallAsync(db);
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var type = Guid.NewGuid();

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Documents" ("Id", "TenantId", "CreatedAt", "FileName", "ContentType", "StorageKey",
                "Sha256", "FileSize", "OcrText", "OcrStatus", "Status", "DocumentTypeId", "ValuesJson", "SuggestionsJson", "OcrEvidenceJson")
            SELECT gen_random_uuid(), CASE WHEN i % 10 = 0 THEN {other} ELSE {tenant} END,
                now(), 'scan-' || i || '.pdf', 'application/pdf', '', '', 0, '', 'Completed', 'Indexed', {type},
                jsonb_build_object('numero_apolice', jsonb_build_object('value', '000' || lpad(i::text, 6, '0'))) ||
                CASE WHEN i % 9 = 0 THEN jsonb_build_object()
                     ELSE jsonb_build_object('placa', jsonb_build_object('value',
                       CASE WHEN i IN (1, 2, 10) THEN 'GED7X12' ELSE 'DOC' || lpad((i % 1500)::text, 4, '0') END)) END,
                jsonb_build_object(), '[]'::jsonb
            FROM generate_series(1, 100000) AS i
            """);
        db.Documents.Add(new GedDocument { TenantId = tenant, DocumentTypeId = type, Status = "NeedsReview",
            ValuesJson = """{"placa":{"value":"GED7X12"}}""" });
        db.Documents.Add(new GedDocument { TenantId = tenant, DocumentTypeId = type, Status = "Indexed",
            ValuesJson = """{"observacao":{"value":"A_%B"}}""" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "Documents" """);

        var queries = new (string Field, string Value, string[] Expected)[]
        {
            ("numero_apolice", "000000001", ["scan-1.pdf"]),
            ("placa", "ged7x12", ["scan-1.pdf", "scan-2.pdf"]),
            ("placa", "GED%X12", []),
            ("placa", "GED_X12", []),
            ("placa", @"GED\X12", []),
        };
        // The explicit cases above establish literal semantics. The absent-plate
        // case uses the underlying policy number, which is valid even without a plate.
        foreach (var (field, value, expected) in queries)
            Require((await Query(field, value)).Order().SequenceEqual(expected.Order()), $"{field}={value}");
        Require((await Query("numero_apolice", "000000009")).SequenceEqual(["scan-9.pdf"]), "Apólice sem placa");
        var absent = await DocumentSearch.FilterConfirmed(db, tenant, type, "placa", "DOC0009")
            .AnyAsync(d => d.FileName == "scan-9.pdf");
        Require(!absent, "Campo ausente não deve aparecer");
        Require((await Query("observacao", "_%")).Length == 1, "Fallback para chaves dinâmicas");

        var indexed = await Measure();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DROP INDEX "IX_Documents_ConfirmedPolicy", "IX_Documents_ConfirmedPlate";
            """);
        var unindexed = await Measure();
        await transaction.RollbackAsync();
        Console.WriteLine($"100.000 documentos. p95 sem índices: {unindexed:F2} ms. Com índices: {indexed:F2} ms.");
        Console.WriteLine($"Redução: {(1 - indexed / unindexed):P1}. Isolamento, literalidade e resultados aprovados.");
        return indexed <= unindexed * 0.70 ? 0 : 1;

        Task<string[]> Query(string field, string value) => DocumentSearch.FilterConfirmed(db, tenant, type, field, value)
            .AsNoTracking().OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Take(25).Select(d => d.FileName).ToArrayAsync();

        async Task<double> Measure()
        {
            var times = new List<double>(60);
            for (var i = 0; i < 70; i++)
            {
                var (field, value, expected) = queries[i % 2];
                var start = Stopwatch.GetTimestamp();
                var actual = await Query(field, value);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Require(actual.Order().SequenceEqual(expected.Order()), $"{field}={value}");
                if (i >= 10) times.Add(elapsed);
            }
            times.Sort();
            return times[(int)Math.Ceiling(times.Count * .95) - 1];
        }
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException($"Resultado inesperado: {scenario}");
    }
}
