// Post Helper: turns a URL or raw text into a Russian Facebook post draft plus an AI-generated image.
// Nothing is published automatically; the user copies the text and downloads the image.

var builder = WebApplication.CreateBuilder(args);

// Secrets: put keys in environment variables (Anthropic__ApiKey, OpenAI__ApiKey)
// or in appsettings.Local.json (git-ignored).
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

// Single-user password protection (Auth:Password). The app refuses to start without it.
builder.AddPasswordAuth();

var app = builder.Build();

// Must come before the static files so that index.html is protected too.
app.UsePasswordAuth();
app.UseDefaultFiles();
app.UseStaticFiles();

var cfg = app.Configuration;

// Anthropic:Model is the default choice in the UI; it must be one of the offered models.
var defaultModel = ModelCatalog.Find(cfg["Anthropic:Model"]) ?? ModelCatalog.Models[0];

// Prices for the cost shown next to the token counts ("Pricing" section of appsettings.json).
var prices = new PriceList(cfg);

app.MapGet("/api/models", () => Results.Ok(new
{
    models = ModelCatalog.Models.Select(m => new { id = m.Id, label = m.Label }),
    defaultModel = defaultModel.Id
}));

app.MapPost("/api/post", async (PostRequest req, CancellationToken ct) =>
{
    var anthropicKey = cfg["Anthropic:ApiKey"];
    if (string.IsNullOrWhiteSpace(anthropicKey))
        return Results.Problem("Anthropic API key is not configured.", statusCode: 500);

    var model = string.IsNullOrWhiteSpace(req.Model) ? defaultModel : ModelCatalog.Find(req.Model);
    if (model is null)
        return Results.BadRequest(new { error = $"Unknown model: {req.Model}" });

    var input = (req.Input ?? "").Trim();
    if (input.Length == 0)
        return Results.BadRequest(new { error = "Input is empty." });
    if (input.Length > 60_000)
        input = input[..60_000];

    string? sourceUrl = null;
    var sourceText = input;

    try
    {
        // A single token that parses as an http(s) URL is treated as a link to fetch.
        if (!input.Any(char.IsWhiteSpace) &&
            Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            sourceUrl = uri.ToString();
            var page = await PageFetcher.FetchAsync(uri, ct);
            sourceText = string.IsNullOrWhiteSpace(page.Title)
                ? page.Text
                : $"{page.Title}\n\n{page.Text}";
            if (sourceText.Trim().Length < 200)
                return Results.BadRequest(new { error = "Could not extract readable text from the page. Paste the text instead." });
        }

        var (post, imagePrompt, modelUsed, usage) = await ClaudeClient.WritePostAsync(
            anthropicKey, model, sourceText, req.Tone ?? "auto", req.Extra ?? "", prices, ct);

        if (sourceUrl != null)
            post += $"\n\nИсточник: {sourceUrl}";

        return Results.Ok(new { post, imagePrompt, sourceUrl, modelUsed, usage });
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        // HttpClient timeout (the browser did not cancel the request).
        return Results.Problem("The request timed out. Try again or choose a faster model.", statusCode: 504);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(ex.Message, statusCode: 502);
    }
});

app.MapPost("/api/image", async (ImageRequest req, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Prompt))
        return Results.BadRequest(new { error = "Image prompt is empty." });

    // Image:Provider = "local" (stable-diffusion.cpp sd-server) or "openai".
    ImageBackend backend;
    var provider = cfg["Image:Provider"] ?? "local";
    if (provider.Equals("openai", StringComparison.OrdinalIgnoreCase))
    {
        var openAiKey = cfg["OpenAI:ApiKey"];
        if (string.IsNullOrWhiteSpace(openAiKey))
            return Results.Problem("OpenAI API key is not configured.", statusCode: 500);
        backend = ImageBackend.OpenAI(openAiKey,
            cfg["OpenAI:ImageModel"] ?? "gpt-image-1",
            cfg["OpenAI:ImageSize"] ?? "1024x1024");
    }
    else if (provider.Equals("local", StringComparison.OrdinalIgnoreCase))
    {
        backend = ImageBackend.Local(
            cfg["LocalImage:Url"] ?? "http://127.0.0.1:1236/v1",
            cfg["LocalImage:Size"] ?? "1024x1024");
    }
    else
    {
        return Results.Problem($"Unknown Image:Provider \"{provider}\" (use \"local\" or \"openai\").", statusCode: 500);
    }

    try
    {
        var (b64, usage) = await ImageClient.GenerateAsync(backend, req.Prompt.Trim(), prices, ct);
        return Results.Ok(new { imageBase64 = b64, usage });
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem("The image request timed out. Try again.", statusCode: 504);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(ex.Message, statusCode: 502);
    }
});

app.Run();

record PostRequest(string? Input, string? Tone, string? Extra, string? Model);
record ImageRequest(string? Prompt);
