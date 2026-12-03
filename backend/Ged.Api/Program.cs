using Ged.Api.Data;
using Ged.Api.Domain;
using Ged.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args is ["--hash-password"])
{
    var password = Console.ReadLine() ?? "";
    Console.WriteLine(GedAuthentication.HashPassword(password));
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("/run/ged/accounts.json", optional: true, reloadOnChange: false);
var auth = new GedAuthentication(builder.Configuration, builder.Environment.IsDevelopment());
GedAuthentication.AddServices(builder, auth);
if (builder.Configuration["Auth:KeyDirectory"] is { Length: > 0 } keyDirectory)
    builder.Services.AddDataProtection().SetApplicationName("GED Dinâmico").PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
builder.Services.AddDbContext<GedDbContext>(x => x.UseNpgsql(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddSingleton<IStorageProvider, LocalStorageProvider>();
builder.Services.AddHttpClient("Docling", client => client.Timeout = TimeSpan.FromSeconds(90));
builder.Services.AddHttpClient("AzureOcr")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<TesseractOcrProvider>();
builder.Services.AddSingleton<IOcrProvider>(services => services.GetRequiredService<TesseractOcrProvider>());
builder.Services.AddSingleton<DocumentExtraction>();
builder.Services.AddSingleton<EvidenceExtraction>();
if (auth.DemoEnabled && builder.Configuration.GetValue<bool>("FolderImport:Enabled"))
    builder.Services.AddHostedService<FolderImportWorker>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddCors(options =>
{
    options.AddPolicy("GedFrontend", policy =>
        policy
            .WithOrigins(
                "http://localhost:8087",
                "http://127.0.0.1:8087"
            )
            .AllowAnyHeader()
            .AllowAnyMethod()
    );
});
var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    if (auth.DemoEnabled) app.UseCors("GedFrontend");
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseRateLimiter();
app.Use(async (ctx, next) =>
{
    if (!ctx.Request.Path.StartsWithSegments("/api"))
    {
        await next();
        return;
    }

    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    var path = ctx.Request.Path.Value?.TrimEnd('/');
    var sessionEndpoint = string.Equals(path, "/api/auth/session", StringComparison.OrdinalIgnoreCase);
    var authWrite = string.Equals(path, "/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "/api/auth/logout", StringComparison.OrdinalIgnoreCase);
    if ((!auth.DemoEnabled || authWrite) && !HttpMethods.IsGet(ctx.Request.Method) &&
        !HttpMethods.IsHead(ctx.Request.Method) && ctx.Request.Headers["X-Ged-Request"] != "1")
    {
        ctx.Response.StatusCode = 403;
        return;
    }

    if (sessionEndpoint || authWrite || string.Equals(path, "/api/health", StringComparison.OrdinalIgnoreCase))
    {
        await next();
        return;
    }

    var tenantId = auth.Resolve(ctx.User);
    if (tenantId is null && auth.DemoEnabled &&
        Guid.TryParse(ctx.Request.Headers["X-Tenant-Id"], out var demoTenant) && demoTenant != Guid.Empty)
        tenantId = demoTenant;
    if (tenantId is null)
    {
        ctx.Response.StatusCode = 401;
        await ctx.Response.WriteAsJsonAsync(new { error = "Entre para acessar o GED." });
        return;
    }

    ctx.Items["TenantId"] = tenantId.Value;
    await next();
});
GedAuthentication.MapEndpoints(app, auth);

var api = app.MapGroup("/api");
static Guid Tenant(HttpContext ctx) => (Guid)ctx.Items["TenantId"]!;
static object ViewDocument(GedDocument d) => new
{
    d.Id, d.FileName, d.ContentType, d.FileSize, d.OcrText, d.OcrStatus, d.OcrProvider, d.Status,
    d.DocumentTypeId, d.DocumentTypeVersion, d.BatchId, d.PhysicalBoxId, d.CreatedAt,
    Values = JsonSerializer.Deserialize<Dictionary<string, FieldResult>>(d.ValuesJson, JsonOptions.Default),
    Suggestions = JsonSerializer.Deserialize<object>(d.SuggestionsJson, JsonOptions.Default)
};

api.MapGet("/health", () => Results.Ok(new { status = "ok", environment = app.Environment.EnvironmentName }));

api.MapGet("/types", async (HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    return Results.Ok((await db.DocumentTypes.AsNoTracking().Where(x => x.TenantId == tenant).OrderBy(x => x.Name).ToListAsync())
        .Select(t => new { t.Id, t.Name, t.Version, t.Active, fields = t.Fields, keywords = t.Keywords }));
});

api.MapPost("/types", async (HttpContext ctx, GedDbContext db, CreateTypeRequest request) =>
{
    var tenant = Tenant(ctx);
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 100 || request.Fields is null || request.Fields.Count == 0 || request.Fields.Count > 100)
        return Results.BadRequest(new { error = "Name and 1-100 fields are required" });
    var invalidKeys = request.Fields.Where(f => string.IsNullOrWhiteSpace(f.Key) || !Regex.IsMatch(f.Key, "^[a-zA-Z][a-zA-Z0-9_]{0,63}$")).Select(f => f.Key).ToArray();
    var duplicateKeys = request.Fields.GroupBy(f => f.Key?.Trim() ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
    if (invalidKeys.Length > 0 || duplicateKeys.Length > 0)
        return Results.BadRequest(new { error = "Invalid or duplicate field keys", invalidKeys, duplicateKeys });
    if (await db.DocumentTypes.AnyAsync(x => x.TenantId == tenant && x.Name == request.Name.Trim())) return Results.Conflict(new { error = "Document type already exists" });
    var type = new DocumentType { TenantId = tenant, Name = request.Name.Trim(), FieldsJson = JsonSerializer.Serialize(request.Fields, JsonOptions.Default), KeywordsJson = JsonSerializer.Serialize(request.Keywords ?? [], JsonOptions.Default) };
    db.DocumentTypes.Add(type);
    await db.SaveChangesAsync();
    return Results.Created($"/api/types/{type.Id}", new { type.Id, type.Name });
});

api.MapPost("/types/preview", async (HttpContext ctx, GedDbContext db, PreviewTypeRequest request, EvidenceExtraction extractor) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.TenantId == tenant && d.Id == request.DocumentId);
    if (doc is null) return Results.NotFound();
    if (doc.OcrStatus != "Completed" || request.Fields is null || request.Fields.Count is < 1 or > 100 ||
        request.Fields.Select(f => f.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Fields.Count)
        return Results.BadRequest(new { error = "Selecione um documento processado e campos com chaves únicas." });
    return Results.Ok(extractor.Extract(doc, request.Fields));
});

api.MapGet("/documents", async (HttpContext ctx, GedDbContext db, Guid? batchId, string? q,
    Guid? typeId, string? field, string? value, int? page, int? pageSize) =>
{
    var tenant = Tenant(ctx);
    var size = Math.Clamp(pageSize ?? 100, 1, 100);
    var offset = (Math.Clamp(page ?? 1, 1, 100_000) - 1) * size;
    IQueryable<GedDocument> docs = db.Documents;
    var filterField = !string.IsNullOrWhiteSpace(field) && !string.IsNullOrWhiteSpace(value);
    if (filterField)
    {
        if (!typeId.HasValue || !await db.DocumentTypes.AsNoTracking()
            .AnyAsync(t => t.Id == typeId.Value && t.TenantId == tenant, ctx.RequestAborted))
            return Results.BadRequest(new { error = "Selecione um tipo de documento válido." });

        docs = db.Documents.FromSql($"""
            SELECT * FROM "Documents"
            WHERE "TenantId" = {tenant} AND "DocumentTypeId" = {typeId.Value}
              AND "Status" = 'Indexed'
              AND strpos(lower("ValuesJson" -> CAST({field} AS text) ->> 'value'), lower({value})) > 0
            """);
    }

    docs = docs.AsNoTracking().Where(x => x.TenantId == tenant);
    if (batchId.HasValue) docs = docs.Where(x => x.BatchId == batchId.Value);
    if (typeId.HasValue) docs = docs.Where(x => x.DocumentTypeId == typeId.Value);
    var limit = size + (page.HasValue ? 1 : 0);
    if (q?.Length > 250) return Results.BadRequest(new { error = "A busca aceita até 250 caracteres." });
    var results = string.IsNullOrWhiteSpace(q)
        ? await docs.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip(offset).Take(limit).ToListAsync(ctx.RequestAborted)
        : await DocumentSearch.FindAsync(db, tenant, batchId, typeId, filterField ? field : null,
            filterField ? value : null, q.Trim(), offset, limit, ctx.RequestAborted);
    if (page.HasValue) return Results.Ok(new { items = results.Take(size).Select(ViewDocument), hasMore = results.Count > size });
    return Results.Ok(results.Take(size).Select(ViewDocument));
});

api.MapGet("/documents/{id:guid}", async (Guid id, HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    var d = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    return d is null ? Results.NotFound() : Results.Ok(ViewDocument(d));
});

api.MapPost("/documents/upload", async (HttpContext ctx, GedDbContext db, IStorageProvider storage, IOcrProvider ocr, DocumentExtraction extractor, EvidenceExtraction evidence, IFormFile file, Guid? batchId, CancellationToken ct) =>
{
    var tenant = Tenant(ctx);
    const long limit = 25 * 1024 * 1024;
    if (file.Length == 0 || file.Length > limit) return Results.BadRequest(new { error = "File must be 1 byte to 25 MB" });
    var accepted = new[] { "application/pdf", "image/png", "image/jpeg", "image/tiff", "image/webp", "text/plain" };
    if (!accepted.Contains(file.ContentType)) return Results.BadRequest(new { error = "Unsupported file type" });
    if (batchId.HasValue && !await db.Batches.AnyAsync(x => x.Id == batchId && x.TenantId == tenant && x.Status == "Open"))
        return Results.BadRequest(new { error = "Batch not found or closed" });
    await using var upload = file.OpenReadStream();
    var (key, hash, size) = await storage.PutAsync(tenant, upload, ct);
    var doc = new GedDocument { TenantId = tenant, FileName = Path.GetFileName(file.FileName), ContentType = file.ContentType, FileSize = size, StorageKey = key, Sha256 = hash, BatchId = batchId };
    db.Documents.Add(doc);
    await db.SaveChangesAsync(ct);
    await Recognize(doc, db, storage, ocr, extractor, evidence, app.Logger, ct);
    await db.SaveChangesAsync(ct);
    return Results.Created($"/api/documents/{doc.Id}", ViewDocument(doc));
}).DisableAntiforgery(); // Same-origin write header is enforced by the API middleware.

api.MapPost("/documents/{id:guid}/retry", async (Guid id, HttpContext ctx, GedDbContext db,
    IStorageProvider storage, IOcrProvider ocr, DocumentExtraction extractor, EvidenceExtraction evidence, CancellationToken ct) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.SingleOrDefaultAsync(d => d.Id == id && d.TenantId == tenant, ct);
    if (doc is null) return Results.NotFound();
    if (doc.OcrStatus != "Failed" || doc.Status == "Indexed")
        return Results.Conflict(new { error = "Apenas documentos com falha de leitura podem ser reprocessados." });

    await Recognize(doc, db, storage, ocr, extractor, evidence, app.Logger, ct);
    await db.SaveChangesAsync(ct);
    return Results.Ok(ViewDocument(doc));
});

api.MapPost("/documents/{id:guid}/apply-template", async (Guid id, ApplyTemplateRequest request, HttpContext ctx, GedDbContext db, EvidenceExtraction extraction) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    var type = await db.DocumentTypes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.DocumentTypeId && x.TenantId == tenant && x.Active);
    if (doc is null || type is null) return Results.NotFound();
    if (doc.OcrStatus != "Completed") return Results.BadRequest(new { error = "OCR is not complete" });
    Apply(type, doc, extraction);
    await db.SaveChangesAsync();
    return Results.Ok(ViewDocument(doc));
});

api.MapPost("/documents/{id:guid}/confirm", async (Guid id, ConfirmRequest request, HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (doc is null) return Results.NotFound();
    if (!doc.DocumentTypeId.HasValue) return Results.BadRequest(new { error = "Apply a document type first" });
    var type = await db.DocumentTypes.FirstOrDefaultAsync(x => x.Id == doc.DocumentTypeId && x.TenantId == tenant);
    if (type is null) return Results.NotFound();
    var allowed = type.Fields.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (request.Values.Keys.Any(k => !allowed.Contains(k))) return Results.BadRequest(new { error = "Unknown field" });
    var values = JsonSerializer.Deserialize<Dictionary<string, FieldResult>>(doc.ValuesJson, JsonOptions.Default) ?? [];
    foreach (var item in request.Values)
    {
        var reviewed = item.Value ?? "";
        var evidence = values.TryGetValue(item.Key, out var original) && original.Value == reviewed
            ? original.Evidence : null;
        values[item.Key] = new FieldResult(reviewed, 1, "human-reviewed", evidence);
    }
    if (type.Fields.Any(f => f.Required && (!values.TryGetValue(f.Key, out var v) || string.IsNullOrWhiteSpace(v.Value))))
        return Results.BadRequest(new { error = "Required fields missing" });
    var culture = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
    var invalid = type.Fields.Where(f => values.TryGetValue(f.Key, out var v) && !string.IsNullOrWhiteSpace(v.Value) &&
        (f.DataType == "date" && !DateOnly.TryParseExact(v.Value.Trim(), new[] { "d/M/yyyy", "yyyy-MM-dd" },
            culture, System.Globalization.DateTimeStyles.None, out _) ||
         f.DataType == "currency" && !decimal.TryParse(v.Value, System.Globalization.NumberStyles.Currency, culture, out _)))
        .Select(f => f.Label).ToArray();
    if (invalid.Length > 0)
        return Results.BadRequest(new { error = $"Revise o formato: {string.Join(", ", invalid)}" });
    doc.ValuesJson = JsonSerializer.Serialize(values, JsonOptions.Default);
    doc.Status = "Indexed";
    await db.SaveChangesAsync();
    return Results.Ok(ViewDocument(doc));
});

api.MapPost("/documents/{id:guid}/pages/{page:int}/ocr", async (Guid id, int page, HttpContext ctx,
    GedDbContext db, IStorageProvider storage, TesseractOcrProvider ocr, CancellationToken ct) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.TenantId == tenant, ct);
    if (doc is null) return Results.NotFound();
    if (doc.ContentType != "application/pdf" || page is < 1 or > 30)
        return Results.BadRequest(new { error = "A seleção por OCR está disponível nas primeiras 30 páginas de PDFs." });
    try
    {
        await using var file = await storage.OpenReadAsync(tenant, doc.StorageKey, ct);
        return Results.Ok(await ocr.ReadPdfPageAsync(file, page, ct));
    }
    catch (Exception error) when (!ct.IsCancellationRequested)
    {
        app.Logger.LogWarning(error, "Page OCR failed for document {DocumentId}", id);
        return Results.Problem("Não foi possível ler esta página. Você pode digitar o valor.", statusCode: 502);
    }
});

api.MapPost("/types/{id:guid}/layout-rule", async (Guid id, LayoutRuleRequest request, HttpContext ctx,
    GedDbContext db, EvidenceExtraction extractor, CancellationToken ct) =>
{
    var tenant = Tenant(ctx);
    var type = await db.DocumentTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id && t.TenantId == tenant && t.Active, ct);
    if (type is null) return Results.NotFound();
    if (type.Version != request.Version) return Results.Conflict(new { error = "O modelo mudou. Atualize a tela e teste novamente." });
    var marker = request.Marker?.Trim() ?? "";
    var label = request.Anchor?.Trim() ?? "";
    if (marker.Length is < 2 or > 200 || label.Length is < 2 or > 200 || request.DocumentId == request.TestDocumentId)
        return Results.BadRequest(new { error = "Informe o identificador e o rótulo e escolha outro documento para testar." });
    var documents = await db.Documents.AsNoTracking().Where(d => d.TenantId == tenant &&
        (d.Id == request.DocumentId || d.Id == request.TestDocumentId) && d.OcrStatus == "Completed").ToListAsync(ct);
    var source = documents.SingleOrDefault(d => d.Id == request.DocumentId && d.DocumentTypeId == id);
    var test = documents.SingleOrDefault(d => d.Id == request.TestDocumentId);
    if (source is null || test is null) return Results.NotFound();
    if (source.Sha256 == test.Sha256 || !source.OcrText.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
        !test.OcrText.Contains(marker, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Use dois arquivos diferentes que contenham o identificador do layout." });
    var fields = type.Fields;
    var index = fields.FindIndex(f => f.Key == request.FieldKey);
    if (index < 0) return Results.BadRequest(new { error = "Campo não encontrado no modelo." });
    var field = fields[index];
    var rules = (field.Layouts ?? []).Where(rule => !string.Equals(rule.Marker, marker, StringComparison.OrdinalIgnoreCase)).ToList();
    rules.Add(new LayoutAnchor(marker, label));
    fields[index] = field with { Layouts = rules };
    var result = extractor.Extract(test, fields)[field.Key];
    var value = result.Source == "layout-anchor" ? result.Value : "";
    if (!request.Publish) return Results.Ok(new { value });
    if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, request.Expected?.Trim(), StringComparison.Ordinal))
        return Results.BadRequest(new { error = "O valor testado deve corresponder ao valor conferido no arquivo de teste." });
    var json = JsonSerializer.Serialize(fields, JsonOptions.Default);
    var changed = await db.DocumentTypes.Where(t => t.Id == id && t.TenantId == tenant && t.Version == request.Version && t.Active)
        .ExecuteUpdateAsync(update => update.SetProperty(t => t.FieldsJson, json).SetProperty(t => t.Version, t => t.Version + 1), ct);
    if (changed == 0) return Results.Conflict(new { error = "O modelo mudou. Atualize a tela e teste novamente." });
    return Results.Ok(new { value, version = type.Version + 1 });
});

api.MapGet("/documents/{id:guid}/file", async (Guid id, HttpContext ctx, GedDbContext db, IStorageProvider storage, CancellationToken ct) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant, ct);
    if (doc is null) return Results.NotFound();
    var stream = await storage.OpenReadAsync(tenant, doc.StorageKey, ct);
    return Results.File(stream, doc.ContentType, enableRangeProcessing: true);
});

api.MapGet("/batches", async (HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    return Results.Ok(await db.Batches.Where(x => x.TenantId == tenant).OrderByDescending(x => x.CreatedAt).ToListAsync());
});
api.MapPost("/batches", async (HttpContext ctx, GedDbContext db, NameRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Name)) return Results.BadRequest();
    var batch = new ProcessingBatch { TenantId = Tenant(ctx), Name = request.Name.Trim() };
    db.Batches.Add(batch); await db.SaveChangesAsync(); return Results.Created($"/api/batches/{batch.Id}", batch);
});
api.MapPost("/batches/{id:guid}/close", async (Guid id, HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    var batch = await db.Batches.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (batch == null) return Results.NotFound();
    if (await db.Documents.AnyAsync(x => x.BatchId == id && x.TenantId == tenant && x.Status != "Indexed")) return Results.Conflict(new { error = "Review pending documents before closing" });
    batch.Status = "Completed"; batch.CompletedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(); return Results.Ok(batch);
});

api.MapGet("/locations", async (HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    return Results.Ok(await db.Locations.Where(x => x.TenantId == tenant).OrderBy(x => x.Name).ToListAsync());
});
api.MapPost("/locations", async (HttpContext ctx, GedDbContext db, LocationRequest request) =>
{
    var tenant = Tenant(ctx);
    if (string.IsNullOrWhiteSpace(request.Name)) return Results.BadRequest();
    if (request.ParentId.HasValue && !await db.Locations.AnyAsync(x => x.Id == request.ParentId && x.TenantId == tenant)) return Results.BadRequest(new { error = "Parent not found" });
    var location = new PhysicalLocation { TenantId = tenant, Name = request.Name, Kind = request.Kind ?? "Location", ParentId = request.ParentId };
    db.Locations.Add(location); await db.SaveChangesAsync(); return Results.Created($"/api/locations/{location.Id}", location);
});
api.MapGet("/boxes", async (HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    return Results.Ok(await db.Boxes.Where(x => x.TenantId == tenant).OrderBy(x => x.Code).ToListAsync());
});
api.MapPost("/boxes", async (HttpContext ctx, GedDbContext db, BoxRequest request) =>
{
    var tenant = Tenant(ctx);
    if (string.IsNullOrWhiteSpace(request.Code) || !await db.Locations.AnyAsync(x => x.Id == request.LocationId && x.TenantId == tenant)) return Results.BadRequest();
    var box = new PhysicalBox { TenantId = tenant, Code = request.Code, LocationId = request.LocationId };
    db.Boxes.Add(box); await db.SaveChangesAsync(); return Results.Created($"/api/boxes/{box.Id}", box);
});
api.MapPost("/documents/{id:guid}/box", async (Guid id, AssignBoxRequest request, HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    var doc = await db.Documents.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (doc == null || !await db.Boxes.AnyAsync(x => x.Id == request.BoxId && x.TenantId == tenant)) return Results.NotFound();
    doc.PhysicalBoxId = request.BoxId; await db.SaveChangesAsync(); return Results.Ok(ViewDocument(doc));
});
api.MapGet("/boxes/{id:guid}/route", async (Guid id, HttpContext ctx, GedDbContext db) =>
{
    var tenant = Tenant(ctx);
    var box = await db.Boxes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant);
    if (box == null) return Results.NotFound();
    var locations = await db.Locations.AsNoTracking().Where(x => x.TenantId == tenant).ToDictionaryAsync(x => x.Id);
    var route = new List<object>();
    var visited = new HashSet<Guid>();
    Guid? current = box.LocationId;
    while (current.HasValue && locations.TryGetValue(current.Value, out var node) && visited.Add(node.Id))
    {
        route.Insert(0, new { node.Id, node.Name, node.Kind }); current = node.ParentId;
    }
    return Results.Ok(new { box.Id, box.Code, route });
});

static async Task Recognize(GedDocument doc, GedDbContext db, IStorageProvider storage,
    IOcrProvider ocr, DocumentExtraction extractor, EvidenceExtraction evidence, ILogger logger, CancellationToken ct)
{
    try
    {
        await using var source = await storage.OpenReadAsync(doc.TenantId, doc.StorageKey, ct);
        evidence.Store(doc, await ocr.ReadAsync(doc.FileName, doc.ContentType, source, ct));
        doc.OcrStatus = "Completed";
        doc.SuggestionsJson = JsonSerializer.Serialize(extractor.Suggest(doc.OcrText), JsonOptions.Default);
        doc.Status = "AwaitingTemplate";
        var types = await db.DocumentTypes.AsNoTracking().Where(x => x.TenantId == doc.TenantId && x.Active).ToListAsync(ct);
        var type = extractor.MatchType(doc.OcrText, types);
        if (type != null) Apply(type, doc, evidence);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        doc.OcrStatus = "Failed"; doc.Status = "NeedsReview";
        doc.SuggestionsJson = JsonSerializer.Serialize(new { error = "OCR failed. Check service logs and Tesseract/Poppler installation." }, JsonOptions.Default);
        logger.LogError(e, "OCR failure for document {DocumentId}", doc.Id);
    }
}

static void Apply(DocumentType type, GedDocument doc, EvidenceExtraction extractor)
{
    var values = extractor.Extract(doc, type.Fields);
    doc.DocumentTypeId = type.Id;
    doc.DocumentTypeVersion = type.Version;
    doc.ValuesJson = JsonSerializer.Serialize(values, JsonOptions.Default);
    // Heuristic extracted values are NEVER auto-approved in the starter; explicit user review required.
    doc.Status = "NeedsReview";
}

// Starter schema creation. Replace with versioned EF migrations before production use.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<GedDbContext>();
    await db.Database.EnsureCreatedAsync();
    await DocumentSearch.InstallAsync(db);
    if (app.Environment.IsDevelopment())
        await InsuranceTemplateSeeder.SeedAsync(db);
}
app.Run();

public sealed record PreviewTypeRequest(Guid DocumentId, List<FieldDefinition> Fields);
public sealed record CreateTypeRequest(string Name, List<FieldDefinition> Fields, List<string>? Keywords);
public sealed record ApplyTemplateRequest(Guid DocumentTypeId);
public sealed record ConfirmRequest(Dictionary<string, string?> Values);
public sealed record NameRequest(string Name);
public sealed record LocationRequest(string Name, string? Kind, Guid? ParentId);
public sealed record BoxRequest(string Code, Guid LocationId);
public sealed record AssignBoxRequest(Guid BoxId);

public sealed record LayoutRuleRequest(int Version, Guid DocumentId, Guid TestDocumentId, string FieldKey, string? Marker, string? Anchor, bool Publish, string? Expected);
