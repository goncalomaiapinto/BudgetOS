using Api.Import;

namespace Api.Endpoints;

public static class ImportEndpoints
{
    public static void MapImportEndpoints(this RouteGroupBuilder api)
    {
        // "Sincronizar Apple Pay": reads the file again; lines already processed are skipped.
        api.MapPost("/import/apple-pay", async (ApplePayImporter importer, CancellationToken ct) => Results.Ok(await importer.SyncAsync(ct)));
    }
}
