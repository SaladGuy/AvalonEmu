import "./styles.css";
import { BRAND, REFRESH_MS } from "./config";
import { loadOverview, saveServerUrl, savedServerUrl } from "./api";
import type { MarketRow, Overview } from "./types";

const app = document.querySelector<HTMLDivElement>("#app")!;
document.title = `${BRAND} dashboard`;

let serverUrl = savedServerUrl();
let query = "";
let demo = true;
let latest: Overview | null = null;
const shown = new Map<string, number>();

function fmt(n: number, digits = 0): string {
  return n.toLocaleString(undefined, { maximumFractionDigits: digits, minimumFractionDigits: digits });
}

function uptime(seconds: number): string {
  const d = Math.floor(seconds / 86400);
  const h = Math.floor((seconds % 86400) / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  return `${d}d ${h}h ${m}m`;
}

function animate(id: string, value: number, digits = 0): string {
  const seen = shown.has(id);
  const from = shown.get(id) ?? value;
  shown.set(id, value);
  if (seen && from !== value) {
    queueMicrotask(() => {
      const el = document.querySelector<HTMLElement>(`[data-anim="${id}"]`);
      if (!el) return;
      const start = performance.now();
      const tick = (now: number) => {
        const t = Math.min(1, (now - start) / 520);
        const eased = 1 - (1 - t) ** 3;
        el.textContent = fmt(from + (value - from) * eased, digits);
        if (t < 1) requestAnimationFrame(tick);
      };
      requestAnimationFrame(tick);
    });
  }
  return fmt(seen ? from : value, digits);
}

function chart(history: { price: number }[]): string {
  if (history.length < 2) return `<p class="muted">No gold history yet.</p>`;
  const w = 640, h = 160, pad = 8;
  const ys = history.map((p) => p.price);
  const min = Math.min(...ys), max = Math.max(...ys);
  const span = Math.max(1, max - min);
  const pts = history.map((p, i) => {
    const x = pad + (i / (history.length - 1)) * (w - pad * 2);
    const y = h - pad - ((p.price - min) / span) * (h - pad * 2);
    return [x, y] as const;
  });
  const line = pts.map((p, i) => `${i ? "L" : "M"}${p[0].toFixed(1)} ${p[1].toFixed(1)}`).join(" ");
  const area = `${line} L${pts.at(-1)![0].toFixed(1)} ${h - pad} L${pts[0][0].toFixed(1)} ${h - pad} Z`;
  return `<svg class="chart" viewBox="0 0 ${w} ${h}" preserveAspectRatio="none" aria-hidden="true">
    <defs><linearGradient id="fade" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#7ee0d0" stop-opacity="0.35"/><stop offset="1" stop-color="#7ee0d0" stop-opacity="0"/></linearGradient></defs>
    <path class="area" d="${area}"></path><path class="line" d="${line}"></path></svg>`;
}

function marketRows(data: Overview): MarketRow[] {
  const rows = [...data.market.cities, ...data.market.blackMarket];
  const q = query.trim().toLowerCase();
  return q ? rows.filter((r) => `${r.item} ${r.market} ${r.side} ${r.trader ?? ""}`.toLowerCase().includes(q)) : rows;
}

function render(): void {
  if (!latest) return;
  const d = latest;
  const wallet = d.characters.characters;
  const silver = wallet.reduce((s, c) => s + c.silver, 0);
  const gold = wallet.reduce((s, c) => s + c.gold, 0);
  const bags = wallet.reduce((s, c) => s + c.inventoryValue, 0);
  const rows = marketRows(d);

  app.innerHTML = `
    <header class="top">
      <div class="brand">
        <img src="./mark.svg" alt="" />
        <div>
          <h1>${BRAND}</h1>
          <p>Local server dashboard</p>
        </div>
      </div>
      <div class="tools">
        <span class="badge ${demo ? "demo" : "live"}">${demo ? "Demo data" : "Live"}</span>
        <span class="muted">${serverUrl}</span>
        <button type="button" id="settings">Settings</button>
      </div>
    </header>

    <section class="hero">
      <article class="card stat"><div class="label">Status</div><div class="value cyan">${d.status.online ? "Online" : "Offline"}</div><div class="hint">${d.status.rules} · ${d.status.serverBuild}</div></article>
      <article class="card stat"><div class="label">Uptime</div><div class="value">${uptime(d.status.uptimeSeconds)}</div><div class="hint">${d.status.maps} maps loaded</div></article>
      <article class="card stat"><div class="label">Players online</div><div class="value" data-anim="online">${animate("online", d.status.playersOnline)}</div><div class="hint">${d.status.bots} bots in the world</div></article>
      <article class="card stat"><div class="label">Gold buy / sell</div><div class="value gold"><span data-anim="buy">${animate("buy", d.exchange.buyPrice)}</span></div><div class="hint">Sell ${fmt(d.exchange.sellPrice)} silver</div></article>
    </section>

    <section class="grid">
      <article class="card">
        <h2>Wallet and inventory</h2>
        <div class="hero" style="grid-template-columns:repeat(3,minmax(0,1fr));margin:0 0 12px">
          <div class="stat"><div class="label">Silver</div><div class="value" data-anim="silver">${animate("silver", silver)}</div></div>
          <div class="stat"><div class="label">Gold</div><div class="value gold" data-anim="gold">${animate("gold", gold)}</div></div>
          <div class="stat"><div class="label">Bag value</div><div class="value cyan" data-anim="bags">${animate("bags", bags)}</div></div>
        </div>
        <div class="scroll wallet-scroll"><table>
          <tr><th>Character</th><th>Where</th><th class="num">Silver</th><th class="num">Gold</th><th class="num">Bag</th></tr>
          ${wallet.map((c) => `<tr><td>${c.name}${c.online ? " · online" : ""}</td><td>${c.cluster}</td><td class="num">${fmt(c.silver)}</td><td class="num">${fmt(c.gold)}</td><td class="num">${fmt(c.inventoryValue)}</td></tr>`).join("")}
        </table></div>
      </article>

      <article class="card">
        <h2>Gold exchange</h2>
        ${chart(d.exchange.history)}
        <div class="scroll"><table>
          <tr><th>Trade</th><th>Who</th><th class="num">Gold</th><th class="num">Silver</th></tr>
          ${d.exchange.recent.length ? d.exchange.recent.map((t) => `<tr><td>${t.side}</td><td>${t.character}</td><td class="num">${fmt(t.gold)}</td><td class="num">${fmt(t.silver)}</td></tr>`).join("") : `<tr><td colspan="4" class="muted">No gold trades since the server started.</td></tr>`}
        </table></div>
      </article>

      <article class="card span-2">
        <h2>Market prices</h2>
        <input class="search" id="search" placeholder="Search item, city or trader" value="${query.replaceAll('"', "&quot;")}" />
        <div class="scroll market-scroll"><table>
          <tr><th>Market</th><th>Item</th><th>Side</th><th class="num">Price</th><th class="num">Qty</th></tr>
          ${rows.map((r) => `<tr><td>${r.market}</td><td>${r.item} · Q${r.quality}</td><td>${r.side}</td><td class="num">${fmt(r.price)}</td><td class="num">${r.amount}</td></tr>`).join("") || `<tr><td colspan="5" class="muted">No matching quotes.</td></tr>`}
        </table></div>
      </article>

      <article class="card">
        <h2>Fame rankings</h2>
        <div class="scroll"><table>
          <tr><th>#</th><th>Name</th><th>Guild</th><th class="num">Fame</th></tr>
          ${d.rankings.rankings.map((r) => `<tr><td>${r.rank}</td><td>${r.name}</td><td>${r.guild || "—"}</td><td class="num">${fmt(r.fame)}</td></tr>`).join("")}
        </table></div>
      </article>

      <article class="card">
        <h2>Online now</h2>
        <div class="scroll"><table>
          <tr><th>Character</th><th>Cluster</th><th class="num">Fame</th></tr>
          ${d.players.players.length ? d.players.players.map((p) => `<tr><td>${p.name}</td><td>${p.cluster}</td><td class="num">${fmt(p.fame)}</td></tr>`).join("") : `<tr><td colspan="3" class="muted">Nobody is in the world.</td></tr>`}
        </table></div>
      </article>

      <article class="card span-2">
        <h2>Gold shop</h2>
        <div class="shop">
          ${d.shop.offers.map((o) => `<article><h3>${o.title}</h3><p>${o.detail}</p><strong>${fmt(o.gold)} gold</strong></article>`).join("") || `<p class="muted">The local shop is off.</p>`}
        </div>
      </article>
    </section>
    <footer>Read-only view of this machine’s server. Demo data appears when the panel cannot be reached.</footer>
    <div class="scrim" id="scrim"></div>
    <aside class="drawer" id="drawer">
      <h2>Settings</h2>
      <p class="muted">The page tries this server URL first. If it is unreachable, the dashboard keeps showing labelled demo data.</p>
      <label>Server URL<input id="url" value="${serverUrl.replaceAll('"', "&quot;")}" /></label>
      <button type="button" id="save">Save and refresh</button>
    </aside>
  `;

  document.querySelector("#settings")?.addEventListener("click", () => toggle(true));
  document.querySelector("#scrim")?.addEventListener("click", () => toggle(false));
  document.querySelector("#save")?.addEventListener("click", () => {
    const input = document.querySelector<HTMLInputElement>("#url");
    if (!input) return;
    serverUrl = input.value.trim() || serverUrl;
    saveServerUrl(serverUrl);
    toggle(false);
    void refresh();
  });
  document.querySelector("#search")?.addEventListener("input", (event) => {
    query = (event.target as HTMLInputElement).value;
    const active = document.activeElement === event.target;
    render();
    if (active) {
      const next = document.querySelector<HTMLInputElement>("#search");
      next?.focus();
      next?.setSelectionRange(query.length, query.length);
    }
  });
}

function toggle(open: boolean): void {
  document.querySelector("#drawer")?.classList.toggle("open", open);
  document.querySelector("#scrim")?.classList.toggle("open", open);
}

async function refresh(): Promise<void> {
  const result = await loadOverview(serverUrl);
  latest = result.data;
  demo = result.demo;
  render();
}

void refresh();
window.setInterval(() => void refresh(), REFRESH_MS);
