# AvalonEmu dashboard

A static, read-only dashboard for a local AvalonEmu server. The game server hosts the built files at
[http://127.0.0.1:8080/dashboard](http://127.0.0.1:8080/dashboard) when the web panel is on.

The page tries a server URL (the page’s own origin when it is served from `/dashboard`, otherwise
`http://127.0.0.1:8080`). If that URL is unreachable it shows labelled **Demo data**. The URL can be
changed in Settings and is stored in `localStorage`.

The display name lives in one constant: `BRAND` in `src/config.ts`.

## Local development

```bash
cd dashboard
npm ci
npm run dev
```

Vite serves the UI on port 5173. Start the game server with the web panel enabled (`Preset: pve`, or
`Web:Enabled` true). For this cross-origin dev page, set `Web:DashboardCors` to true.

```bash
npm run build
npm run preview
```

## Server publish

From the repository root, `dotnet build` and

```bash
dotnet publish src/AlbionLocal.Server -c Release -r win-x64 --self-contained true
```

rebuild the dashboard when `npm` is on `PATH` and copy `dashboard/dist` to `wwwroot/dashboard` next to
the server. The committed `dashboard/dist` is used when Node is not installed. Set
`SkipDashboardBuild=true` to skip the npm step.

Open the panel, then the dashboard:

- Panel: http://127.0.0.1:8080/
- Dashboard: http://127.0.0.1:8080/dashboard

## Optional Vercel deploy

This is a secondary path. In Vercel, set the project root to `dashboard`. The included `vercel.json`
builds the static site. On the game server set:

```jsonc
"Web": {
  "Enabled": true,
  "DashboardCors": true
}
```

`Web:DashboardOrigins` defaults to `*.vercel.app`, `http://localhost:*` and `http://127.0.0.1:*`.
CORS and Chrome Private Network Access stay off until `Web:DashboardCors` is true. The hosted page
then reads `http://127.0.0.1:8080` from the browser on the same PC.

## API

All routes are GET, JSON, and read-only:

| Path | Contents |
|---|---|
| `/api/dashboard/overview` | Every section below in one payload |
| `/api/dashboard/status` | Online flag, uptime, builds, rules |
| `/api/dashboard/players` | Characters currently in the world |
| `/api/dashboard/characters` | Wallets and bag market value (display units) |
| `/api/dashboard/exchange` | Gold buy/sell rate, history, recent fills |
| `/api/dashboard/rankings` | Fame board |
| `/api/dashboard/market` | Simulated city quotes and Black Market bids |
| `/api/dashboard/shop` | Local gold shop catalog |
