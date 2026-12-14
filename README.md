# Post Helper

Paste a link or text (English or Russian) -> get a short Russian Facebook post in your voice
(with the tone you choose) and an AI-generated image. You copy the text, download the image
and post it yourself. Nothing is published automatically.

The whole app (page, images, API) is behind a single password, so it can run on the internet
for one person.

## Run locally

1. Install the .NET 10 SDK or newer.
2. Provide the password and API keys, either as environment variables:

       set Auth__Password=<at least 12 characters>
       set Anthropic__ApiKey=sk-ant-...
       set OpenAI__ApiKey=sk-...   (only with Image:Provider = openai)

   or in `appsettings.Local.json` (git-ignored):

       {
         "Auth": { "Password": "<at least 12 characters>" },
         "Anthropic": { "ApiKey": "sk-ant-..." },
         "OpenAI": { "ApiKey": "sk-..." }
       }

   The app refuses to start without a password.
3. `dotnet run`, then open http://localhost:5080 and sign in.

## Run on the internet

- **HTTPS only.** The sign-in cookie is marked `Secure`, so the site must be served over HTTPS
  (any host with automatic TLS, or a reverse proxy such as Caddy/nginx in front of the app).
  Browsers allow it on plain `http://localhost` only.
- Set `Auth__Password`, `Anthropic__ApiKey` and `OpenAI__ApiKey` as environment variables or
  secrets of the hosting service. Do not put them in `appsettings.json`.
- Listening address: the host usually sets it (`ASPNETCORE_URLS` or `ASPNETCORE_HTTP_PORTS`).
  Otherwise set `ASPNETCORE_URLS=http://0.0.0.0:8080` and point the proxy at that port.
- Use a long random password (a password manager can generate one). Login is limited to
  5 attempts per 5 minutes.
- To sign out every device (for example if the password leaked), change `Auth__Password` and
  restart: existing sessions stop working.
- Sessions last 30 days. If the host has no persistent disk, you will need to sign in again
  after each restart or redeploy; that is expected.

## Settings (appsettings.json)

- `Anthropic:Model` - model used for the text.
- `Pricing` - USD per 1M input/output tokens per model, used for the cost shown next to the token
  counts. It is an estimate from these numbers, not your bill: update them when prices change
  (Anthropic and OpenAI pricing pages). A model without an entry shows tokens only. Haiku 5.5 is
  more expensive for prompts over 100K tokens; this app never sends prompts that long.
- `Image:Provider` - where images are generated: `local` (default) or `openai`.
- `LocalImage:Url` / `LocalImage:Size` - a local stable-diffusion.cpp `sd-server` (OpenAI-compatible
  API, no key) and the image size. The image has Russian text on it, so the server must run a model
  whose text encoder handles Cyrillic: `flux3-image-klein` with the Qwen3-VL encoder
  (`start-nina-flux3.bat`, port 1236) writes it correctly; FLUX.1 dev (T5 encoder) does not.
  Start the server before generating images.
- `OpenAI:ImageModel` / `OpenAI:ImageSize` - image model and size when `Image:Provider` is `openai`.
  `gpt-image-1` may require organization verification in the OpenAI console; change the model name
  if your account differs.
