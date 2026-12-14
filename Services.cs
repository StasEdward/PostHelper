using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>Downloads a web page and extracts its readable text. Blocks non-public addresses (SSRF guard).</summary>
public static class PageFetcher
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxChars = 12_000;

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // Redirects are followed manually so every hop can be validated.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; PostHelper/1.0)");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        return client;
    }

    public static async Task<(string Title, string Text)> FetchAsync(Uri uri, CancellationToken ct)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            if (!await IsPublicHostAsync(uri))
                throw new InvalidOperationException("The URL points to a non-public address.");

            using var resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);

            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
            {
                uri = loc.IsAbsoluteUri ? loc : new Uri(uri, loc);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            var html = await ReadLimitedAsync(resp, ct);
            return Extract(html);
        }

        throw new InvalidOperationException("Too many redirects.");
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length >= MaxBytes) break;
        }

        var encoding = Encoding.UTF8;
        var charset = resp.Content.Headers.ContentType?.CharSet?.Trim('"');
        if (!string.IsNullOrEmpty(charset))
        {
            try { encoding = Encoding.GetEncoding(charset); } catch (ArgumentException) { /* keep UTF-8 */ }
        }
        return encoding.GetString(ms.ToArray());
    }

    private static (string Title, string Text) Extract(string html)
    {
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.Singleline;

        var title = Regex.Match(html, "<meta[^>]+property=[\"']og:title[\"'][^>]+content=[\"']([^\"']*)[\"']", o).Groups[1].Value;
        if (string.IsNullOrWhiteSpace(title))
            title = Regex.Match(html, "<title[^>]*>(.*?)</title>", o).Groups[1].Value;
        title = WebUtility.HtmlDecode(title).Trim();

        // Drop non-content blocks.
        html = Regex.Replace(html, @"<!--.*?-->", " ", o);
        html = Regex.Replace(html, @"<(script|style|noscript|svg|nav|header|footer|aside|form)\b.*?</\1>", " ", o);

        // Prefer <article> when it holds a meaningful amount of text.
        var article = Regex.Match(html, @"<article\b.*?</article>", o);
        if (article.Success && article.Length > 500)
            html = article.Value;

        html = Regex.Replace(html, @"</(p|div|li|h[1-6]|tr|blockquote)>|<br\s*/?>", "\n", o);
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t ]+", " ");
        text = Regex.Replace(text, @"\s*\n\s*", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();

        if (text.Length > MaxChars) text = text[..MaxChars];
        return (title, text);
    }

    private static async Task<bool> IsPublicHostAsync(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost);
            return addresses.Length > 0 && addresses.All(a => !IsPrivate(a));
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0 || b[0] == 10 || b[0] == 127
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        // IPv6: link-local, site-local, unique-local (fc00::/7), multicast.
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC;
    }
}

/// <summary>Claude models offered in the UI, and what each one supports.</summary>
public static class ModelCatalog
{
    /// <param name="ServerFallback">
    /// Whether the API can re-run a declined request on another model (server-side "fallbacks").
    /// Haiku 5.5 has no server-side fallback, so the parameter must not be sent for it.
    /// </param>
    public sealed record ModelInfo(string Id, string Label, bool ServerFallback);

    public static readonly IReadOnlyList<ModelInfo> Models =
    [
        new("claude-haiku-5-5", "Haiku 5.5 - fast, cheapest", ServerFallback: false),
        new("claude-sonnet-5-5", "Sonnet 5.5 - balanced", ServerFallback: true),
        new("claude-opus-5-5", "Opus 5.5 - best quality, slower", ServerFallback: true),
    ];

    public static ModelInfo? Find(string? id) => Models.FirstOrDefault(m => m.Id == id);
}

/// <summary>Calls the Anthropic Messages API to produce the Russian post and an English image prompt.</summary>
public static class ClaudeClient
{
    // Larger models think longer; keep the whole request (with retries) well under this.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };
    private const int MaxRetries = 2;

    private const string SystemPrompt = """
        You write Facebook posts in Russian on behalf of the account owner, in the first person.

        Rules for the post:
        - Write a SHORT retelling of the source in your own words: 2-4 short paragraphs, about 400-900 characters.
        - Apply the requested emotional tone naturally (e.g. humor, regret, outrage). Keep it human, not theatrical.
        - Use only facts present in the source. Do not invent numbers, quotes or details.
        - Do not copy sentences from the source. Quote at most a few words.
        - No clickbait, no emoji spam (0-2 emoji at most).
        - End with 2-4 relevant hashtags in Russian.
        - Do NOT add a source link; it is added separately.
        - The source may be in English or Russian; the post is always in Russian.

        Rules for the image prompt (in English; only the text that appears ON the image is Russian):
        The image is a square, detail-rich cover in the style of an infographic YouTube thumbnail: it must
        stop the scroll, and someone who only looks at the picture should learn the main news, 3-4 key facts
        and the joke of the post. Fill it with meaningful details, not empty background.

        First plan the image (silently) from these building blocks, all taken from the source and the post:
        1. Headline: a punchy Russian hook of 2-6 words about the MAIN news (what a reader must remember),
           often a question or with a twist from the post's joke (e.g. "Конец света от ИИ отменяется?").
           Not a side detail or the metaphor.
        2. Central visual metaphor: prefer a comparison or image from the source itself (e.g. "AI is grown
           like a plant" -> a robot watering an Earth-shaped sprout in a pot); otherwise invent a clear one.
           Show it with expressive characters whose emotions match the tone (a calm expert, a cheerful robot,
           a panicking developer...). Never a generic "robot at a laptop".
        3. Speech bubble: the key quote or number from the source, shortened to 2-5 words
           (e.g. "Риск намного ниже 10%").
        4. Fact cards: a row of 2-3 dark glass cards with neon edges at the bottom, each with a simple icon
           and a 2-4 word caption that makes sense on its own, naming one key fact or proposal
           (e.g. speedometer icon + "Ограничение скорости", not just "Скорость").
        5. Joke prop: a pinned paper note, checklist, mug or sign whose TEXT carries the humor of the post,
           e.g. a note "План на будущее:" with green checks next to "Развивать ИИ" and "Следить за рисками"
           and an empty red box next to "Отменять человечество". The punchline must be written, not drawn.
        6. Background storytelling: 1-2 props without text that illustrate the main news (e.g. a monitor
           with a nuclear mushroom cloud crossed out by a red X for "the AI doom risk is lower"), plus
           setting details (a TV news microphone for an interview, server racks).
        Use the blocks that fit the story; a typical cover uses 5-6 of them.

        Then write the prompt:
        - Give every element an explicit place: headline at the top, metaphor and characters in the middle,
          fact cards along the bottom, joke note in a corner, props in the background.
        - Put every on-image text in double quotes, spelled exactly and correctly. Keep small texts (cards,
          note items, labels) to 2-4 common words that still carry the meaning; avoid rare words longer
          than about 13 letters outside the headline. At most about 9 text pieces in total. Product and company names may stay in Latin.
        - Describe the headline as huge bold letters, white and bright yellow with a thick dark outline.
        - Facts, numbers and quotes on the image must come from the source; do not invent any.
        - Style by tone: a bright glossy Pixar-like 3D cartoon with saturated colors and warm light for
          humor, delight and neutral news; dark, dramatic cinematic digital art with neon blue and red
          accents for hacks, threats, outrage, worry or regret. Always: high detail, sharp focus.
        - Real people: show them only as generic cartoon characters (e.g. "a calm tech CEO in a dark hoodie");
          do not describe their real appearance. Their name or role may appear in a caption. No copyrighted
          characters and no real company logos; hint at a brand with a simple motif (e.g. a whale sticker
          for DeepSeek) or write its name as text.
        - One paragraph of 150-250 words.

        Output EXACTLY this format and nothing else:
        ===POST===
        <the Russian post>
        ===IMAGE_PROMPT===
        <the English image prompt>
        """;

    /// <returns>
    /// The post, the image prompt, the model that actually wrote it (differs after a fallback)
    /// and the tokens spent.
    /// </returns>
    public static async Task<(string Post, string ImagePrompt, string ModelUsed, TokenUsage Usage)> WritePostAsync(
        string apiKey, ModelCatalog.ModelInfo model, string source, string tone, string extra,
        PriceList prices, CancellationToken ct)
    {
        var toneText = tone switch
        {
            "humor" => "light humor, a friendly joke or two",
            "sarcasm" => "dry sarcasm",
            "regret" => "regret and sadness",
            "outrage" => "indignation and outrage (stay civil, no insults)",
            "delight" => "delight and enthusiasm",
            "concern" => "worry and concern",
            "neutral" => "calm, neutral, factual",
            _ => "choose the emotion that fits the story best"
        };

        var user = new StringBuilder();
        user.AppendLine($"Tone: {toneText}");
        if (!string.IsNullOrWhiteSpace(extra))
            user.AppendLine($"Extra instructions from the owner: {extra.Trim()}");
        user.AppendLine();
        user.AppendLine("Source:");
        user.AppendLine(source);

        var body = new JsonObject
        {
            ["model"] = model.Id,
            // Current models think before answering by default, and thinking counts toward
            // max_tokens, so leave room for it (the post itself is short).
            ["max_tokens"] = 16000,
            ["system"] = SystemPrompt,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = user.ToString()
            })
        };
        // If the model's safety classifier declines, let the API retry on its recommended model.
        if (model.ServerFallback)
            body["fallbacks"] = "default";

        var (status, json) = await SendAsync(body.ToJsonString(), apiKey, model.ServerFallback, ct);
        if (status >= 400)
            throw new InvalidOperationException(DescribeError(status, json, model.Id));

        var root = JsonNode.Parse(json);
        var stopReason = root?["stop_reason"]?.GetValue<string>();
        if (stopReason == "refusal")
        {
            var category = root?["stop_details"]?["category"]?.GetValue<string>();
            throw new InvalidOperationException(
                $"The model declined this source{(category is null ? "" : $" (category: {category})")}. " +
                "Try another model or different text.");
        }
        if (stopReason == "max_tokens")
            throw new InvalidOperationException("The model ran out of output tokens. Try again or shorten the source.");

        // The content may start with "thinking" (and, after a fallback, "fallback") blocks;
        // the answer is in the "text" blocks.
        var text = string.Concat(
            (root?["content"]?.AsArray() ?? [])
                .Where(b => b?["type"]?.GetValue<string>() == "text")
                .Select(b => b?["text"]?.GetValue<string>() ?? ""));
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException(
                $"Unexpected response from the Anthropic API (stop_reason: {stopReason ?? "none"}).");

        var m = Regex.Match(text, @"===POST===\s*(.*?)\s*===IMAGE_PROMPT===\s*(.*)", RegexOptions.Singleline);
        if (!m.Success)
            throw new InvalidOperationException("The model returned an unexpected format. Try again.");

        var modelUsed = root?["model"]?.GetValue<string>() ?? model.Id;
        var usage = ReadUsage(root?["usage"], model.Id, modelUsed, prices);
        return (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim(), modelUsed, usage);
    }

    /// <summary>
    /// Input = uncached + cache-write + cache-read tokens; output includes thinking.
    /// After a server-side fallback the top-level usage covers only the last attempt,
    /// so the per-attempt "iterations" are summed instead, each at its own model's price.
    /// </summary>
    private static TokenUsage ReadUsage(JsonNode? usage, string requestedModel, string servedModel, PriceList prices)
    {
        if (usage is null) return new TokenUsage(0, 0, null, null, false);

        var iterations = usage["iterations"] as JsonArray;
        var fellBack = servedModel != requestedModel
                       || iterations?.Any(i => Str(i?["type"]) == "fallback_message") == true;
        var parts = iterations is { Count: > 0 }
            ? iterations.Where(i => i is not null).Select(i => i!)
            : [usage];

        long input = 0, output = 0, thinking = 0;
        var hasThinking = false;
        decimal? cost = 0m;
        foreach (var p in parts)
        {
            long fresh = Num(p["input_tokens"]),
                 cacheWrite = Num(p["cache_creation_input_tokens"]),
                 cacheRead = Num(p["cache_read_input_tokens"]),
                 outTokens = Num(p["output_tokens"]);
            input += fresh + cacheWrite + cacheRead;
            output += outTokens;
            if (p["output_tokens_details"]?["thinking_tokens"] is { } t)
            {
                thinking += Num(t);
                hasThinking = true;
            }

            // Which model ran this attempt: named on the entry, or the fallback model for the
            // attempt that produced the message; without iterations it is the served model.
            var attemptModel = Str(p["model"])
                               ?? (iterations is { Count: > 0 } && Str(p["type"]) != "fallback_message"
                                   ? requestedModel
                                   : servedModel);
            var price = prices.Find(attemptModel);
            // Cache writes cost 1.25x the input price, cache reads 0.1x.
            cost = price is null || cost is null
                ? null
                : cost + price.Cost(fresh + cacheWrite * 1.25m + cacheRead * 0.1m, outTokens);
        }

        // After a fallback the exact bill depends on how the declined attempt is charged.
        return new TokenUsage(input, output, hasThinking ? thinking : null, cost, Approximate: fellBack);
    }

    internal static long Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Sends the request, retrying briefly on rate limits, overload (529) and server errors.</summary>
    private static async Task<(int Status, string Body)> SendAsync(
        string body, string apiKey, bool withFallback, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-api-key", apiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");
            if (withFallback)
                req.Headers.Add("anthropic-beta", "server-side-fallback-2026-07-01");

            using var resp = await Http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            var status = (int)resp.StatusCode;

            var retryable = status is 408 or 409 or 429 or >= 500;
            var delay = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 << attempt);
            if (!retryable || attempt >= MaxRetries || delay > TimeSpan.FromSeconds(20))
                return (status, json);

            await Task.Delay(delay, ct);
        }
    }

    private static string DescribeError(int status, string json, string modelId)
    {
        string? type = null, message = null;
        try
        {
            var error = JsonNode.Parse(json)?["error"];
            type = error?["type"]?.GetValue<string>();
            message = error?["message"]?.GetValue<string>();
        }
        catch (System.Text.Json.JsonException) { /* not JSON */ }

        return (status, type) switch
        {
            (401, _) => "The Anthropic API key is invalid.",
            (404, _) or (_, "not_found_error") => $"Model {modelId} is not available for this API key. Choose another model.",
            (429, _) => "Rate limit reached. Wait a minute and try again.",
            (529, _) or (_, "overloaded_error") => $"{modelId} is overloaded right now. Try again or choose another model.",
            _ => $"Anthropic API error {status}: {Trim(message ?? json)}"
        };
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "..." : s;
}

/// <summary>
/// Tokens spent on one request. Thinking is part of Output; null when the API does not report it.
/// CostUsd is null when a model's price is not configured; Approximate marks a cost that may differ
/// from the bill (e.g. after a fallback).
/// </summary>
public sealed record TokenUsage(long Input, long Output, long? Thinking, decimal? CostUsd, bool Approximate);

/// <summary>USD per 1M tokens for one model.</summary>
public sealed class Price
{
    public decimal Input { get; set; }
    public decimal Output { get; set; }

    public decimal Cost(decimal inputTokens, long outputTokens) =>
        (inputTokens * Input + outputTokens * Output) / 1_000_000m;
}

/// <summary>
/// Model prices from the "Pricing" configuration section (USD per 1M tokens, keyed by model id).
/// Update them there when providers change prices; a model without a price shows no cost.
/// </summary>
public sealed class PriceList(IConfiguration config)
{
    private readonly Dictionary<string, Price> _prices = new(
        config.GetSection("Pricing").Get<Dictionary<string, Price>>() ?? [],
        StringComparer.OrdinalIgnoreCase);

    public Price? Find(string model) => _prices.GetValueOrDefault(model);
}

/// <summary>
/// Where images are generated: the OpenAI Images API, or a local stable-diffusion.cpp sd-server,
/// which offers the same OpenAI-compatible /v1/images/generations endpoint.
/// </summary>
public sealed record ImageBackend(string Name, string BaseUrl, string? ApiKey, string? Model, string Size, bool IsLocal)
{
    public static ImageBackend OpenAI(string apiKey, string model, string size) =>
        new("OpenAI", "https://api.openai.com/v1", apiKey, model, size, IsLocal: false);

    // sd-server serves the model it was started with, so no model name is sent.
    public static ImageBackend Local(string baseUrl, string size) =>
        new("Local image server", baseUrl.TrimEnd('/'), null, null, size, IsLocal: true);
}

/// <summary>Calls an OpenAI-compatible Images API and returns a base64-encoded image.</summary>
public static class ImageClient
{
    // A local server may need to load the model first; keep this generous.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };

    /// <returns>The base64 image and the tokens spent (null if the backend does not report them).</returns>
    public static async Task<(string ImageBase64, TokenUsage? Usage)> GenerateAsync(
        ImageBackend backend, string prompt, PriceList prices, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["prompt"] = prompt,
            ["size"] = backend.Size,
            ["n"] = 1
        };
        if (backend.Model is not null)
            body["model"] = backend.Model;
        // gpt-image-* always return base64 and reject this parameter; sd-server needs it.
        if (backend.IsLocal)
            body["response_format"] = "b64_json";

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{backend.BaseUrl}/images/generations")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(backend.ApiKey))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", backend.ApiKey);

        HttpResponseMessage resp;
        try
        {
            resp = await Http.SendAsync(req, ct);
        }
        catch (HttpRequestException ex) when (backend.IsLocal)
        {
            throw new InvalidOperationException(
                $"The local image server at {backend.BaseUrl} is not reachable ({ex.Message}). " +
                "Start it (e.g. start-nina-flux3.bat in the stable-diffusion.cpp folder) and try again.");
        }

        using var _ = resp;
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"{backend.Name} error {(int)resp.StatusCode}: {(json.Length > 400 ? json[..400] + "..." : json)}");

        var root = JsonNode.Parse(json);
        var b64 = root?["data"]?[0]?["b64_json"]?.GetValue<string>()
                  ?? throw new InvalidOperationException("The image response contained no image data.");

        // gpt-image-* models report token usage; older image models (dall-e-*) do not.
        // The input here is only the text prompt, so it is priced at the text input rate.
        TokenUsage? usage = null;
        if (root?["usage"] is { } u)
        {
            long input = ClaudeClient.Num(u["input_tokens"]), output = ClaudeClient.Num(u["output_tokens"]);
            usage = new TokenUsage(input, output, null,
                backend.Model is null ? null : prices.Find(backend.Model)?.Cost(input, output), Approximate: false);
        }
        return (b64, usage);
    }
}
