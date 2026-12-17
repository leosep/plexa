# Installing Plexa for a customer

Each customer gets a separate installation: one app, one SQL Server database and one file folder. Never share a database
between customers.

## Before you start

- A SQL Server the app can reach, and an empty database called `Plexa`.
- A dedicated SQL login that is `db_owner` of that database only. The app needs it to apply migrations. Do not use `sa`.
- A domain with HTTPS through a reverse proxy (IIS, nginx, Caddy). The app itself only speaks HTTP.
- An SMTP account, for invitations and password recovery.

## Settings

Copy `.env.example` to `.env` and fill in the values. The "Production checklist" in the [README](../README.md) explains each one.
The minimum is `ConnectionStrings__Default`, `Bootstrap__AdminEmail`, `Bootstrap__AdminPassword`, `App__PublicUrl`,
`AllowedHosts` and the `Smtp__*` group.

## Option A: Docker

```bash
docker compose up -d --build
```

Files, encryption keys and logs live in the `plexa-storage` and `plexa-logs` volumes.

## Option B: without Docker

Build the package on your machine, with the .NET SDK:

```bash
dotnet publish src/Plexa.Web -c Release -o publish
```

On the server, install the ASP.NET Core Runtime of the same version and run `dotnet Plexa.Web.dll` from that folder as a
service, with the settings as environment variables plus these:

| Variable | Value |
|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` |
| `ASPNETCORE_URLS` | `http://127.0.0.1:8080`, so that only the proxy can reach it |
| `Database__MigrateOnStartup` | `true` |
| `Storage__Root` | A folder **outside** the app folder, for example `D:\PlexaData\files` |
| `DataProtection__KeysPath` | Another folder outside it, for example `D:\PlexaData\keys` |

Without the last two, files and keys are stored inside the app folder and **replacing it during an update deletes them**.

## First start

1. Open `/health`: it must answer `Healthy`.
2. Sign in with the bootstrap administrator and change nothing else until you have removed `Bootstrap__AdminPassword`
   from the settings and restarted.
3. Invite a person from Administration → Members and check that the email arrives.
4. Upload a document to a project and download it.

## Backups

Back up these together, every day, and keep a copy off the server:

- The database (`BACKUP DATABASE`).
- The files folder and the keys folder (or the `plexa-storage` volume). Without the keys, people have to sign in again and
  the saved mailbox passwords cannot be read.

Restore a copy on another machine before handing over the installation, and repeat it from time to time.

## Updating

1. Back up the database and the files.
2. Stop the app and replace its folder (or run `docker compose up -d --build` on the new version).
3. Start it. Migrations are applied automatically; if one fails, the app does not start and the reason is in the log.
4. To go back, restore **both** the previous version and the database backup.

## What to deliver

Deliver the published package or the image, this guide and the licence agreement. Do not deliver `spec/`, `prompts/`,
`docs/screenshots/`, `AGENTS.md` or your own `.env`.
