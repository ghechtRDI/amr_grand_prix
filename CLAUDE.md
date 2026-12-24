# CLAUDE.md

Guidance for Claude Code when working in this repository.

## Project Overview
Full-stack app for managing Alaska Mountain Runners Grand Prix race results, standings, and statistics.

## Tech Stack
- **Frontend**: React 19 + Vite (rolldown-vite), React Router, Tailwind CSS v4 + shadcn/ui (`src/components/ui/`), TanStack Table, react-hook-form
- **Backend**: .NET 9 Web API, ASP.NET Identity, JWT auth, EF Core + PostgreSQL
- **LLM**: Anthropic API (prod) / Ollama (dev) for race results extraction
- **Testing**: xUnit, Moq, FluentAssertions, EF Core InMemory, `Microsoft.AspNetCore.Mvc.Testing`

## Development Commands

### Running locally
```bash
docker-compose up -d mailhog          # Terminal 1 - email testing

cd AmrGrandPrix.API                   # Terminal 2 - API (Postgres must be running)
dotnet ef database update --context ApplicationDbContext   # first time only
dotnet run                            # http://localhost:8080

cd AmrGrandPrix.Client                # Terminal 3 - Client
npm install                           # first time only
npm run dev                           # http://localhost:5173
```

### LLM configuration (dev)
`Llm:Provider` config defaults to `"Anthropic"`.
```bash
cd AmrGrandPrix.API
dotnet user-secrets set "Llm:Anthropic:ApiKey" "sk-ant-..."
```
For Ollama instead: `docker-compose up -d ollama`, pull a model, then set `"Llm": { "Provider": "Ollama" }` in `appsettings.Development.json`.

### Build, lint, test
```bash
cd AmrGrandPrix.API && dotnet build
cd AmrGrandPrix.Client && npm run lint

dotnet test
dotnet test --filter "FullyQualifiedName~GrandPrixCalculationServiceTests"
dotnet test --filter "FullyQualifiedName~GrandPrixCalculationServiceTests.MethodName"
```

### Database migrations
```bash
cd AmrGrandPrix.API
dotnet ef migrations add <MigrationName> --context ApplicationDbContext
dotnet ef database update --context ApplicationDbContext
```
`--context` is required because there is a second, read-only context (`SearchDbContext`), which never gets migrations of its own. Postgres won't drop or retype a column used by the `search.*` views: such a migration must drop and recreate the view.

After a model change, regenerate the ERD (`DOCS/ERD.md`, a Mermaid diagram built from the EF model by `AmrGrandPrix.API.Tests/Infrastructure/ErdGenerator.cs`); `ErdTests` fails in CI when it's stale:
```bash
UPDATE_ERD=1 dotnet test --filter "FullyQualifiedName~ErdTests"
```

## Architecture

### Backend (`AmrGrandPrix.API/`)

**Data model** (`Models/`):
- `RaceSeries` — a recurring event (e.g. "Mount Marathon Race"); owns its `RaceVariant`s
- `RaceVariant` — a course run year after year within a series (e.g. Knoya's "Full Monty"/"Dome"/"Happy Trails", MMR's "Adult"/"Junior"); has `Aliases` (alternate names, used to match LLM section labels), `IsGrandPrixByDefault`, `DisplayOrder`, and course records. Single-course series have one variant named "Standard" (APIs return `courseVariant: null` for these)
- `Race` — one year's running of one variant (unique per `RaceVariantId` + `Year`) with `IsGrandPrixRace` (defaults from the variant but can be overridden per year, e.g. Knoya moves the GP to the Dome in snowy years), `Year`, `Date`. Name/series come from the variant — use `RaceProjections.ToDto` / `RaceProjections.DisplayName`
- `Runner` — person with gender, verified DOB, an estimated birth date range (`EstimatedDobEarliest`/`EstimatedDobLatest`, narrowed by every result's age or age category; `EstimatedBirthYear` is a computed, unmapped property — see `Common/BirthDateRange.cs`), name, `PreferredName`, and `AlternateNames` (extra full names used by `RunnerMatchingService`). Duplicate records are merged via `RunnerMergeService` (see below)
- `RaceResult` — links Runner to Race with time, place, age, gender, status (Finished/DNF/DNS/DQ); `IsAgeInferred` marks an age taken from the matched runner because the file listed none (the race results Age Group tab then notes that age groups may be incomplete; the standings Age Divisions/Breakdown tabs list the year's affected GP races from `GET api/standings/{year}/season`'s `racesWithIncompleteAges`)
- `GrandPrixPoints` — computed points per runner per race, split by Division (OpenMale/OpenFemale/OpenNonbinary/AgeMale/AgeFemale/AgeNonbinary); Nonbinary runners score in their own division, ranked only against other nonbinary finishers
- `GrandPrixStanding` — season standings per runner per division, best-4-races logic
- `GrandPrixSeason` — per-year finalization (`IsFinalized`, `FinalizedAt`, `FinalizedBy`). While a year is finalized its points/standings are locked: recalculation and result save/edit/delete on its GP races return 409 (`GrandPrixSeasonFinalizedException` backstop in `GrandPrixCalculationService`). Admins finalize/un-finalize from Results Management (`POST /api/standings/{year}/finalize|unfinalize`); unfinalized years show as tentative on runner pages
- `UploadBatch` — tracks file uploads; includes LLM audit fields (RawLlmJson, LlmModel, LlmInputTokens, LlmOutputTokens). `RaceId` is null while a multi-variant upload is pending (held against `RaceSeriesId` + `RaceDate` + `IncludedVariantIds` instead); it's set on save

**Scoring rules** (`Models/GrandPrixConstants.cs`, `Services/GrandPrix/GrandPrixCalculationService.cs`):
- Open Division: top 20 finishers per gender score points (100/90/85…1), juniors included; +10 bonus for course record (`RaceResult.IsNewRecord`, set by admins in Data Review's "CR" column or when editing a result on the race results page). Only a race's gender winner (fastest finished time) can hold one — `Services/ResultsProcessing/CourseRecordRules.cs`; save/edit return 400 otherwise, and a record holder who is beaten by an added or edited result loses the flag. Junior-only courses (`RaceVariant.IsAgeGroupOnly`, e.g. Bird Ridge's "Jack's Run", MMR "Junior") score age groups only
- Age Division: top 5 per age category score 5/4/3/2/1
- Standings: best 4 races count; ties broken by best race, then 2nd/3rd/4th best; runners still level share a rank
- Run the Gamut: finishing 7+ of the year's GP events (series with a GP race), scoring or not. Finishing the GP race or a `RaceVariant.CountsTowardGamut` course (Knoya "Dome", Gov Peak "Uphill Only") completes the event; two courses in one series count once. `GrandPrixCalculationService.GetGamutCompletionsAsync` is the single source for both the standings flag and the Gamut tab
- Age categories: "17 and Under", "19-29", "30-39", "40-49", "50-59", "60-69", "70-79", "80-89"

**Results upload pipeline** (`Services/`):
1. `ResultsController.UploadResults` receives the file, pulls its text out (`ILlmExtractionService.ExtractTextAsync`: PdfPig / plain text / ClosedXML), stores it on a new `UploadBatch` with status `Extracting`, queues it on `ExtractionJobs`, and returns **202** — the LLM call can take minutes, longer than Cloudflare's 100 s proxy timeout
2. `ExtractionWorker` (hosted `BackgroundService`) drains the queue one batch at a time via `ExtractionJobRunner`, calling the configured `ILlmProvider`; the batch becomes `Pending` (with `RawLlmJson`) or `Failed` (with `ExtractionError`). Batches left `Extracting` by a restart are re-queued on startup; deleting a batch cancels its job. The client polls `GET api/results/upload/{id}` — live `rowsExtracted` (counted from the Anthropic stream by `StreamedRowCounter`) vs `expectedRows` (`ResultRowEstimator`) drives the progress bar, and once ready it returns the processed results
3. LLM returns structured JSON: `sections[].{name, gender, course, rows[].{place, name, age, gender, time_string, status, notes}}` (hinted with the series' variant names)
4. `ResultsProcessingService` converts `List<ExtractedSection>` → `List<ResultRow>` (validates, parses times, resolves gender from section header), `FlagTimesNotInSource` warns on any time that isn't in the file's text (an LLM misread), then `AssignVariants` maps each section's course label to a `RaceVariant` by name/alias
5. `RunnerMatchingService` fuzzy-matches names to existing `Runner` records (name candidates from `RunnerNames.NameCandidates`, shared with claim matching and the duplicate finder). **`DOCS/RUNNER_MATCHING.md` is the authoritative description of matching** (thresholds, weights, name candidates, age handling, what saving changes on a matched runner) — update it in the same change as any matching code. Planned work: `DOCS/RUNNER_MATCHING_IMPROVEMENTS_PLAN.md`
6. User reviews in the wizard (rows for other variants are routed to that variant's race for the year, created on demand) and saves via `ResultsController.SaveResults`. When Step 1 has 2+ variants ticked (multi-variant upload) no race is created up front: the LLM is told the file contains only those variants, sections are routed only to them, and each variant's race is created at save time only if it had results. Whole sections can be removed in Data Review (e.g. ones the LLM duplicated). A runner has at most one result per race: Data Review flags rows whose matched runner already has a result in the target race (e.g. a re-uploaded file), and `SaveResults` skips them (and repeats of a runner within one upload), reporting them in `SkippedResults`. A unique `(RaceId, RunnerId)` index on `RaceResults` is the backstop (a concurrent save that trips it gets a 409) "Save Draft" stores the review state (edited rows + per-group race picks) as opaque client JSON on `UploadBatch.ReviewDraftJson` via `PUT api/results/batch/{id}/draft` (no results saved, no GP recalculation); `ResumeBatch` returns it as `reviewDraft` and `DataReviewStep` restores it. Saving the results clears the draft
7. `GrandPrixCalculationService` recalculates standings for Grand Prix races

**LLM services** (`Services/LlmExtraction/`):
- `ILlmExtractionService` — text extraction (`ExtractTextAsync`) and LLM call + JSON parsing (`ExtractFromTextAsync`)
- Background extraction: `ExtractionJobs` (singleton in-memory queue + live progress + per-job cancellation; the `UploadBatch` row is the durable state), `ExtractionWorker`, `ExtractionJobRunner`. Single app instance assumed
- `ILlmProvider` — abstraction over Anthropic (`AnthropicLlmProvider`, Claude Haiku 5.5; the tool must not be forced, because that skips the model's thinking and it then drops most rows) and Ollama (`OllamaLlmProvider`, `/api/chat` with `format: "json"`)
- Text extractors: `PdfTextExtractor` (PdfPig), `CsvTextExtractor`, `XlsxTextExtractor` (ClosedXML)
- Config keys: `Llm:Provider`, `Llm:Anthropic:ApiKey`/`Model`, `Llm:Ollama:BaseUrl`/`Model`

**Controllers**: `AuthController`, `RacesController` (`GET years` — years with at least one result, feeds the Results Management and Results browser year pickers), `RaceSeriesController` (series + variant CRUD, series/variant merge, per-variant statistics), `ResultsController`, `RunnersController`, `StandingsController` (incl. `GET {year}/breakdown/{gender}` — per-race points for Overall + every age group, one column per series; `GET {year}/gamut` — Run the Gamut finishers with the events each completed), `UserManagementController`, `StatsController` (`GET summary` — anonymous, 5-min `IMemoryCache`d site totals for the landing page: races/years/athletes with results), `SeoController` (`/robots.txt`, `/sitemap.xml` — built by `Services/Seo/SitemapBuilder.cs`, cached 1 h, URLs from `Site:PublicUrl`). `GET api/standings/{year}/open/{gender}?top=N` limits to the first N ranks (landing-page leader snapshot)

**Ask / natural-language search** (`Services/Ask/`, `POST api/ask`, signed-in users; spike): `AskService` runs a short tool loop (Anthropic C# SDK, Claude Haiku 5.5) in which the model only picks filters for two tools, `search_results` (`ResultSearchService`) and `search_standings` (`StandingsSearchService`: Grand Prix season standings with the race points behind them); the services validate them and query `SearchDbContext`, and the client shows those rows directly, with the filters used, under the model's sentence or two. Both tools take a `runners` list (`RunnerFilter`), where "me" is the runner the user's account is linked to (`Asker`, looked up by `AskController`; unlinked users are told to claim their results, never matched by account name); `in_common` compares runners on shared races or courses. `SearchDbContext` maps only the `search.race_results`/`courses`/`grand_prix_standings`/`grand_prix_points` views (created in the `SearchViews` and `SearchGrandPrixViews` migrations), which must hold public fields only (`ResultSearchServiceTests` asserts the list). Bad or misleading searches (e.g. ranking times across courses) throw `ResultSearchException`, whose message goes back to the model. Config `Ask:Model`/`Effort`/`MaxModelCalls`/`QuestionsPerDay` (per user, in memory)/`ApiKey` (defaults to `Llm:Anthropic:ApiKey`). Each question is logged with its outcome and token counts, without the user. No Run the Gamut, cross-runner counts, or follow-up questions yet

**Runner merge** (`Services/Runners/RunnerMergeService.cs`, Admin/Manager endpoints on `RunnersController`): `GET potential-duplicates` lists runner pairs with a 75%+ match (name similarity ≥75% across legal/preferred/alternate names, weighted 70%, plus gender 15% and birth year within 2 years 15% — unknown birth year doesn't count against a pair), skipping pairs with results in the same race and pairs an admin marked "not a match" (`RunnerNotDuplicate`, one row per pair stored smaller-ID-first; `GET|POST|DELETE not-duplicates` lists/dismisses/restores them; a merge carries the source's rulings over to the target). `GET {id}/merge-preview/{sourceId}` describes a merge without changing anything; `POST {id}/merge` moves the source's results, GP points, claims, and account link to the target, adds both full names to the target's `AlternateNames`, fills fields the target lacks (DOB, email, etc.) from the source, deletes the source, and rebuilds standings for affected years. Blocked (400) if both runners have a result in the same race or both are linked to user accounts; 409 if a finalized GP year would change. `GET manage` is the admin runner list (searches alternate names too) and `GET {id}/manage` one admin record; `PUT {id}` also takes `PreferredName`/`AlternateNames`. `GET directory` (anonymous) feeds the public Athletes page: name, gender, current age (+ estimated flag), result count, best Open-division GP season total — never DOB, birth year, email, or alternate names (`AthleteDirectoryTests` asserts this; `RunnerDto` carries no DOB either because it's in the public standings leaderboards)

**Auth**: JWT bearer tokens, ASP.NET Identity, email confirmation via MailHog in dev. `ResultsController` requires `Admin`/`Manager` role; standings/results reads are `[AllowAnonymous]`.

**Database**: `ApplicationDbContext` extends `IdentityDbContext<ApplicationUser>`. Connection string via user secrets: `dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Database=amr_grand_prix;..."`

### Frontend (`AmrGrandPrix.Client/src/`)

- **UI system**: Tailwind CSS v4 + shadcn/ui primitives in `components/ui/` (button, card, table, tabs, select, alert-dialog, etc.), styled with `class-variance-authority`; `lib/utils.js` has the `cn()` class merger. Themes via `hooks/useTheme.js`: light, dark, and grayscale "gray" (red kept only for `--destructive`; nav toggle cycles them; each non-light theme is a class on `<html>` with its tokens in `index.css`, and gray also remaps Tailwind's hue palettes to neutral so hard-coded `bg-amber-500` etc. stay gray).
- **Layout & feature components**: `components/layout/`, `components/auth/`, `components/upload/`
- **Racer Management** (`pages/admin/RunnerManagement.jsx`, `/admin/runners`): "Possible Duplicates" (client-side name search, "Not a match" with Undo, and a toggle to view/restore dismissed pairs) and "All Racers" tabs; edit DOB/preferred/alternate names (`components/runner-management/EditRunnerDialog.jsx`) and merge runners through a preview-and-confirm modal (`MergeRunnersDialog.jsx`)
- **Landing** (`pages/Landing.jsx`, `/`, public): site hero (results archive intro, `components/landing/MountainRidge.jsx` SVG, site totals) then a Grand Prix section (rules + top-5 Open leaders for the latest year with standings). `components/layout/Footer.jsx` renders on every page; unknown routes render `pages/NotFound.jsx`. Roadmap for SEO/GA: `DOCS/SEO_ANALYTICS_LANDING_PLAN.md`
- **Analytics** (`lib/analytics.js`, `components/layout/RouteTracker.jsx`): GA4 loads only when `VITE_GA_MEASUREMENT_ID` is set at build time (production deploy passes the `GA_MEASUREMENT_ID` repo variable as a Docker build arg; dev/sandbox never load it) and never for Admins/Managers or on `/admin/*`. `RouteTracker` sends `page_view` after a short delay so the title has settled. Custom events go through `trackEvent` and must never carry names or search text — keep `pages/Privacy.jsx` (`/privacy`) in step. Setup: `DOCS/DEPLOYMENT_SETUP.md` → Google Analytics
- **Page metadata** (`hooks/usePageMeta.js`): every page sets its title (`"<page> | Alaska Mountain Runners"`), description, canonical, and `noindex` — data-driven pages call the hook, static/auth/admin routes are wrapped in `components/layout/PageMeta.jsx` in `App.jsx`
- **Athletes** (`pages/Athletes.jsx`, `/athletes`, public): sortable/searchable/paged `DataTable` of every runner, default sort top GP score desc. Admins/Managers get a pencil per row, and an "Edit Racer" button on `RunnerProfile`, both via `hooks/useEditRacer.jsx` (fetches `GET api/runners/{id}/manage`, opens the shared `EditRunnerDialog`)
- **Results upload wizard** (`pages/admin/ResultsUpload.jsx`): 4 steps — Race Selection → File Upload → Data Review → Confirmation, each in `components/upload/`. LLM handles extraction automatically; no column-mapping step.
- **Ask** (`components/ask/AskDrawer.jsx`, signed-in; mounted by `AskGate` in `App.jsx`, no route of its own): a floating "Ask" button on every page opens a right-side drawer, which can go full screen. The page behind stays usable, and the conversation is kept in memory across navigation (cleared by logout or reload). `AskAnswer.jsx` shows the AI answer and the result/standings tables from `POST api/ask`; keep the `/privacy` section in step
- **Auth** (`contexts/AuthContext.jsx`, `services/authService.js`, `hooks/useAuth.js`, `useRequireAuth.js`, `useRequireRole.js`): JWT stored in context, auto-refresh.
- Vite proxies `/api` to the backend in development.

## Key Implementation Notes

- `GrandPrixCalculationService` has its own local scoring table that duplicates `GrandPrixConstants` — the constants file is the source of truth
- `Runner.FullName` is a computed property; `entity.Ignore(r => r.FullName)` in `ApplicationDbContext`
- Saving results folds each row's age/category into the runner's estimated birth date range (new runners start from it); a verified DOB always wins when reading an age (`AgeCalculator`). Age is optional on upload: a row with neither age nor category takes the matched runner's age/category (`AgeCalculator.InferResultAge`, never fed back into the estimate), otherwise it's saved ageless and skipped by the age divisions
- `RaceSeedingService` seeds the known series/variant catalog (idempotent, no races) on every startup in development, and elsewhere only when the database has no series yet (so admin renames/merges stick)
- Production: `Dockerfile.production` builds the SPA into `wwwroot` (served by the API through an `index.html` fallback in `Program.cs`; unknown `/api/*` stays 404) plus an EF migrations bundle (`efbundle`); `docker-compose.prod.yml` runs Caddy → app → Postgres. Infra is Terraform in `terraform/`, CI/CD in `.github/workflows/`; setup steps in `DOCS/DEPLOYMENT_SETUP.md`
- LLM audit data (raw JSON, model name, token counts) is stored on `UploadBatch` for every upload
- **SEO fallback**: `Services/Seo/SpaPageResolver.cs` mirrors the client route table in `App.jsx` — add new client routes there too. Unknown paths and missing IDs get the app shell with a 404; auth/profile/admin pages and runners who could be under 18 (no verified DOB and `EstimatedDobLatest` within 18 years or unknown, `SearchIndexing`) get `noindex` (meta tag + `X-Robots-Tag`) and are left out of the sitemap. For link previews, `SpaIndexHtml` fills each page's title, description, canonical, Open Graph/Twitter tags, and JSON-LD (`Organization`/`WebSite` on `/`, `SportsEvent` on race results) into `index.html` — keep titles/descriptions in step with the client's `usePageMeta` calls. Minors' pages get a generic "Runner Profile" title so their name isn't in previews. The OG image is `AmrGrandPrix.Client/public/og-image.png`, generated from `branding/og-image.svg` (see `branding/README.md`)
