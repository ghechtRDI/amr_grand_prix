# CLAUDE.md

Guidance for Claude Code when working in this repository.

## Project Overview
Full-stack app for managing Alaska Mountain Runners Grand Prix race results, standings, and statistics.

Local setup, ports, and LLM provider configuration: `README.md` (Quick Start).

## Read first
These load automatically only when Claude opens files there with the Read tool, so read the relevant one before working in that folder (including through shell commands):
- `AmrGrandPrix.API/CLAUDE.md` — migrations and ERD, data model, scoring rules, results upload pipeline, runner matching and merging, Ask search
- `AmrGrandPrix.Client/CLAUDE.md` — UI system and themes, pages, analytics, page metadata

## Rules that apply everywhere
- The public athlete directory (`GET api/runners/directory`) never returns DOB, birth year, email, or alternate names, and `RunnerDto` never carries DOB (it's in the public standings leaderboards). The `search.*` views behind Ask must hold public fields only
- Analytics events (`trackEvent`) must never carry names or search text; keep `/privacy` in step with analytics and Ask changes
- `SearchDbContext` is read-only and never gets migrations; always pass `--context ApplicationDbContext` to `dotnet ef`
- Never force the extraction tool in `AnthropicLlmProvider`: that skips the model's thinking and it then drops most rows

## Cross-cutting notes
- Production: `Dockerfile.production` builds the SPA into `wwwroot` (served by the API through an `index.html` fallback in `Program.cs`; unknown `/api/*` stays 404) plus an EF migrations bundle (`efbundle`); `docker-compose.prod.yml` runs Caddy → app → Postgres. Infra is Terraform in `terraform/`, CI/CD in `.github/workflows/`; setup steps in `DOCS/DEPLOYMENT_SETUP.md`
- **SEO fallback**: `Services/Seo/SpaPageResolver.cs` mirrors the client route table in `App.jsx` — add new client routes there too. Unknown paths and missing IDs get the app shell with a 404; auth/profile/admin pages and runners who could be under 18 (no verified DOB and `EstimatedDobLatest` within 18 years or unknown, `SearchIndexing`) get `noindex` (meta tag + `X-Robots-Tag`) and are left out of the sitemap. For link previews, `SpaIndexHtml` fills each page's title, description, canonical, Open Graph/Twitter tags, and JSON-LD (`Organization`/`WebSite` on `/`, `SportsEvent` on race results) into `index.html` — keep titles/descriptions in step with the client's `usePageMeta` calls. Minors' pages get a generic "Runner Profile" title so their name isn't in previews. The OG image is `AmrGrandPrix.Client/public/og-image.png`, generated from `branding/og-image.svg` (see `branding/README.md`)
