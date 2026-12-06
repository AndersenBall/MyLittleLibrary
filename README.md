# MyLittleLibrary

MyLittleLibrary is built with a modern web application stack:

- **React** provides the user-facing web application.
- **.NET** powers the application backend and its server-side functionality.
- **RavenDB** is the database used for application data.

Together, these technologies provide a React-based client, a .NET application layer, and RavenDB for data storage.

The API foundation is an ASP.NET Core Minimal API targeting .NET 10.

## Repository layout

- [`backend/MyLittleLibrary.Api`](backend/MyLittleLibrary.Api) contains the API. `Program.cs` stays at the project root; handlers and models are grouped by feature, and authentication, hosting, and persistence have dedicated folders.
- [`backend/MyLittleLibrary.IntegrationTests`](backend/MyLittleLibrary.IntegrationTests) contains the API integration tests and is part of `backend/MyLittleLibrary.sln`.
- [`frontend/src`](frontend/src) groups the app shell and routes, shared book components, import/export, stats, and API client code. Frontend tests are in [`frontend/tests`](frontend/tests).

## Backend architecture

- **Keep [`Program.cs`](backend/MyLittleLibrary.Api/Program.cs) as the API map.** Define every route there, including its HTTP method, path, authorization, and OpenAPI metadata. Map it directly to a named handler. Keep middleware order visible, but put middleware implementation in its own file.
- **Put request handling and business logic in handlers.** Handlers validate inputs, enforce business rules, coordinate persistence and external calls, and return HTTP results. For example, `POST /api/reading-history/books` maps directly to [`ReadingHistoryHandler.SaveBook`](backend/MyLittleLibrary.Api/ReadingHistory/ReadingHistoryHandler.cs), which validates and saves a personal book.
- **Keep catalog browsing separate from personal writes.** [`CatalogHandler`](backend/MyLittleLibrary.Api/Catalog/CatalogHandler.cs) searches and browses catalog suggestions and shows the current user’s memberships. [`ReadingHistoryHandler`](backend/MyLittleLibrary.Api/ReadingHistory/ReadingHistoryHandler.cs) manages personal books, copy details, library membership, reading states, and reviews.
- **Keep dependency injection wiring readable.** Put new application-specific registrations, factories, and options setup in a focused extension next to the dependency. Call the extension from `Program.cs` rather than defining the setup inline. Use [`AddRavenDb()`](backend/MyLittleLibrary.Api/Persistence/RavenDbExtensions.cs) as the pattern; simple framework registrations can stay visible.
- **Share logic with a clear responsibility.** [`BookStore`](backend/MyLittleLibrary.Api/Catalog/BookStore.cs) saves catalog documents and the personal book in one transaction. Don’t add service or repository layers just to pass calls through.
- **Keep each entity’s models and mappings together.** One file should show how an entity is stored, what the API accepts, what it returns, and how those representations map to each other. For example, [`LibraryEdition.cs`](backend/MyLittleLibrary.Api/Catalog/LibraryEdition.cs) contains the shared RavenDB edition document and its catalog mapping; [`ReadingHistoryEntry.cs`](backend/MyLittleLibrary.Api/ReadingHistory/ReadingHistoryEntry.cs) contains the personal book entry, requests, and gallery projection. Follow the same pattern for other entities and their DTOs.

## Run locally with Docker

From the repository root:

```sh
docker compose -f compose.yaml -f compose.dev.yaml up --build
```

Open My Library at <http://localhost:18081> or go to [Add Books](http://localhost:18081/add) to search Open Library by title, author, or ISBN. The Vite dev server proxies `/health` and `/api` to the API. Swagger is at <http://localhost:18080/swagger>. Both host ports bind to loopback. Stop Compose with `Ctrl+C`.

Hot reload is enabled for development with the Compose command above: Vite reloads frontend source edits, and `dotnet watch` applies backend source edits or automatically restarts the API when a change requires it. The source directories are mounted into their containers, so ordinary code edits do not require rebuilding the images. Backend hot reload is provided by the opt-in `compose.dev.yaml` override.

The opt-in `compose.dev.yaml` uses one fixed server-side identity. Everyone with access to this private development instance uses the same dev shelf. Never expose this mode publicly. The API rejects `Auth__EnableLocalDevIdentity=true` in any environment other than `Local`. `/health` remains public.

The API creates the `MyLittleLibrary` RavenDB database on startup. RavenDB is reachable only on the project network and stores data in the `mylittlelibrary_ravendb-data` volume. Keep that volume when recreating containers. For a standalone API, set `RavenDb__Url` and `RavenDb__Database` to your RavenDB instance and database.

For Open Library's identified API rate limit, set `MYLITTLELIBRARY_OPEN_LIBRARY_CONTACT_EMAIL` for Compose (or `OpenLibrary__ContactEmail` for a standalone API). Without a valid address the app uses the lower anonymous limit. Choose a cover from the available pictures; new copies default to the first available cover. Missing or broken covers display a placeholder.

Search returns works with optional edition suggestions. For title and author results whose exact work ID is already in RavenDB, the add form offers all saved edition page counts, covers, and ISBNs without fetching Open Library edition pages. For other results, you can browse Open Library editions one page at a time. Choosing an edition to prefill the form is optional. An exact ISBN lookup can select a suggestion, but does not save that ISBN on your copy unless you choose or enter it. Correct any suggested page count before saving, or leave it unknown.

**Add to Library** and **Mark as read** are independent actions on the same personal book. Either can create it; adding the other membership keeps the saved copy values. Search and browsing do not save catalog records. The first save fetches all Open Library edition pages, not just the English suggestions shown in the picker. The API commits the work, missing editions, and personal book in one transaction; if a page fails, nothing is committed. Completed works reuse the catalog. `LibraryBooks/{workId}` and `LibraryEditions/{editionId}` are shared catalog documents, and selecting an edition does not implicitly set a personal ISBN.

Each owner has at most one `ReadingHistoryEntries/{ownerKey}/{workId}` document per work. A library membership is represented by `AddedToLibraryAt`; a non-null reading state places the book in Reading History. Both views use the same cover, page count, format, and ISBN. Removing one membership preserves the other and its shared copy details; removing the last deletes the personal book. Removing the reading state also clears its rating, review, and dates.

`ToBeRead` allows no reading metadata, `CurrentlyReading` allows an optional start date, and `Read` and `DidNotFinish` allow optional dates, stars, and a review. New `Read` and `DidNotFinish` entries without a finish date use today's UTC date. Only `Read` entries count toward books-read stats, and pages read use the book’s current personal page count.

**Start with an empty RavenDB database.** The app initializes the database and indexes on startup.

StoryGraph imports use the first work with a confirmed exact ISBN match. Stored matches are ordered by work ID; Open Library matches follow provider order. Only when no exact ISBN match is found does the importer try to resolve a single work by exact normalized title and compatible author. Ambiguous and unresolved rows are reported without stopping later rows. Owned rows add library membership and a reading state to the personal book; unowned rows add only the reading state. Reimport preserves saved copy details and any existing reading state and review.

On `realtornow-jeb`, private Tailscale Serve maps [the React app](https://realtornow-jeb.tail69be98.ts.net:8445/) to `127.0.0.1:18081` and [Swagger](https://realtornow-jeb.tail69be98.ts.net:8444/swagger) to `127.0.0.1:18080`.

## Build the combined application image

From the repository root:

```sh
docker build -t mylittlelibrary-app:local .
```

The image builds React and publishes its static assets with the ASP.NET Core API. One ASP.NET Core process serves the UI, `/api`, and `/health` on port `8080`. The browser uses the same origin for both the UI and API; no Vite server or Node.js runtime is needed. The development Compose workflow above is unchanged.

The app container still needs a reachable RavenDB instance (`RavenDb__Url`, `RavenDb__Database`). Set `Auth0__Domain`, `Auth0__Audience`, and `Auth0__ClientId` at container runtime. ASP.NET Core exposes only these public Auth0 values to the UI, so the same image can use different values in QA and production. This command builds the image only; it does not provision or deploy either environment.

## Hosted authentication settings (future)

Auth0 integration is code only; no tenant is configured or exercised here. Without the Local identity, the API requires `Auth0__Domain` (hostname only) and `Auth0__Audience` at startup and expects RS256-signed access tokens. The hosted React app reads these settings and `Auth0__ClientId` from `/app-config.json` on startup. The frontend uses the app origin for its callback and logout return URL and calls the API on that same origin. No client secret belongs in the browser.

For future standalone API development after hosted authentication is configured, `dotnet run --project backend/MyLittleLibrary.Api` uses `http://localhost:5127` by default; `/health` returns HTTP 200 when ready. For day-to-day development without Auth0, use the Compose command above instead.

## Frontend checks and API client

With Compose running, execute these from the repository root:

```sh
docker compose exec frontend npm run typecheck
docker compose exec frontend npm test
docker compose exec frontend npm run build
docker compose exec frontend npm run api:generate
```

`api:generate` regenerates the checked-in Fetch client from `frontend/openapi.json`. When the API contract changes, run `docker compose exec frontend npm run api:refresh` to fetch the running API's Swagger document and regenerate the client. For a standalone API, run `OPENAPI_URL=http://127.0.0.1:5127/swagger/v1/swagger.json npm --prefix frontend run api:refresh` with the actual listener URL. Commit the updated snapshot and generated files together.

The StoryGraph import tests use a synthetic CSV fixture under `frontend/tests/fixtures/`. Keep personal exports out of Git. To regression-test the original attachment locally with Node 24, run `STORYGRAPH_PRIVATE_FIXTURE="$PWD/.git/info/storygraph.private.csv" npm --prefix frontend test` from the repository root. These tests stub the catalog and library APIs and never write to your library.

## Backend integration tests

With the .NET 10 SDK, run from the repository root:

```sh
dotnet test backend/MyLittleLibrary.sln --configuration Release
```

This is the routine backend check locally and on pull requests targeting `main`. It runs the real API in-process, starts its own RavenDB server with a disposable database per scenario, and stubs Open Library at the HTTP handler. Ownership checks use a TestServer-only identity scheme; they do not run or mock Auth0. No Compose stack, development database, or Open Library access is required.
