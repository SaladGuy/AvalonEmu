(function(){const a=document.createElement("link").relList;if(a&&a.supports&&a.supports("modulepreload"))return;for(const r of document.querySelectorAll('link[rel="modulepreload"]'))s(r);new MutationObserver(r=>{for(const i of r)if(i.type==="childList")for(const t of i.addedNodes)t.tagName==="LINK"&&t.rel==="modulepreload"&&s(t)}).observe(document,{childList:!0,subtree:!0});function l(r){const i={};return r.integrity&&(i.integrity=r.integrity),r.referrerPolicy&&(i.referrerPolicy=r.referrerPolicy),r.crossOrigin==="use-credentials"?i.credentials="include":r.crossOrigin==="anonymous"?i.credentials="omit":i.credentials="same-origin",i}function s(r){if(r.ep)return;r.ep=!0;const i=l(r);fetch(r.href,i)}})();const M="AvalonEmu",q="avalonemu.dashboard.serverUrl",O=12e3,R="http://127.0.0.1:8080";function k(){return typeof location<"u"&&location.pathname.startsWith("/dashboard")?location.origin:R}const h=Date.now(),_={status:{online:!0,playersOnline:1,bots:4,maps:18,uptimeSeconds:16420,startedUtc:new Date(h-1642e4).toISOString(),serverBuild:"demo",clientBuild:"local",rules:"Pve",localEconomy:!0,localShop:!0,simulatedMarkets:!0,blackMarket:!0},players:{count:1,players:[{name:"Rowan",cluster:"0000",silver:184220,gold:246,fame:91440}]},characters:{characters:[{name:"Rowan",cluster:"0000",online:!0,silver:184220,gold:246,fame:91440,inventoryValue:38640},{name:"Ash",cluster:"1000",online:!1,silver:42110,gold:18,fame:22080,inventoryValue:9870}]},exchange:{enabled:!0,buyPrice:5042,sellPrice:4941,history:Array.from({length:24},(e,a)=>({at:h-(23-a)*36e5,price:4980+Math.round(Math.sin(a/3)*48+a*1.4)})),recent:[{at:h-18e4,character:"Rowan",side:"buy",gold:4,silver:20168},{at:h-92e4,character:"Rowan",side:"sell",gold:2,silver:9882},{at:h-24e5,character:"Ash",side:"buy",gold:1,silver:5010}]},rankings:{enabled:!0,rankings:[{rank:1,name:"Rowan",fame:91440,guild:"Night Ledger"},{rank:2,name:"Ash",fame:22080,guild:""},{rank:3,name:"Mira",fame:14600,guild:"Night Ledger"},{rank:4,name:"Borin",fame:9220,guild:""}]},market:{simulated:!0,cities:[{location:"0000",market:"Thetford",item:"T4_ORE",quality:1,side:"sell",price:186,amount:42,trader:"NPC Alder"},{location:"0000",market:"Thetford",item:"T4_ORE",quality:1,side:"buy",price:142,amount:60,trader:"NPC Mira"},{location:"1000",market:"Lymhurst",item:"T5_WOOD",quality:1,side:"sell",price:410,amount:28,trader:"NPC Rowan"},{location:"2000",market:"Bridgewatch",item:"T4_MAIN_SWORD",quality:3,side:"sell",price:18400,amount:1,trader:"NPC Elin"},{location:"3004",market:"Martlock",item:"T6_METALBAR",quality:1,side:"buy",price:1120,amount:16,trader:"NPC Tomas"},{location:"4000",market:"Fort Sterling",item:"T4_HIDE",quality:1,side:"sell",price:204,amount:55,trader:"NPC Vera"},{location:"3003",market:"Caerleon",item:"T5_BAG",quality:2,side:"sell",price:22800,amount:1,trader:"NPC Kira"}],blackMarket:[{location:"BM:3003",market:"Black Market",item:"T4_MAIN_SWORD",quality:1,side:"buy",price:1920,amount:12,trader:"NPC Rook"},{location:"BM:3003",market:"Black Market",item:"T6_ARMOR_PLATE_SET1",quality:3,side:"buy",price:14400,amount:4,trader:"NPC Bran"}]},shop:{enabled:!0,categories:["Featured","Equipment","Mounts","Supplies","Premium","Cosmetics"],offers:[{id:1,category:"Equipment",title:"Vanguard sword",item:"T4_MAIN_SWORD",count:1,quality:3,gold:6,detail:"T4 sword, outstanding quality"},{id:5,category:"Mounts",title:"Riding horse",item:"T3_MOUNT_HORSE",count:1,quality:1,gold:6,detail:"T3 saddle mount"},{id:8,category:"Supplies",title:"Field medicine",item:"T4_POTION_HEAL",count:10,quality:1,gold:4,detail:"10 T4 healing potions"},{id:23,category:"Premium",title:"30 Days Premium",item:"",count:1,quality:1,gold:3750,detail:"30 days of Premium status"},{id:12,category:"Equipment",title:"Master's blade",item:"T6_MAIN_SWORD",count:1,quality:4,gold:50,detail:"T6 sword, excellent quality"},{id:7,category:"Mounts",title:"Direwolf",item:"T6_MOUNT_DIREWOLF",count:1,quality:1,gold:120,detail:"T6 swift mount"}]}};function A(){try{return localStorage.getItem(q)?.trim()||k()}catch{return k()}}function N(e){localStorage.setItem(q,e.replace(/\/+$/,""))}async function P(e){const a=e.replace(/\/+$/,""),l=new AbortController,s=window.setTimeout(()=>l.abort(),3500);try{const r=await fetch(`${a}/api/dashboard/overview`,{signal:l.signal,headers:{Accept:"application/json"}});if(!r.ok)throw new Error(`HTTP ${r.status}`);const i=await r.json();if(!i?.status||!i.characters)throw new Error("unexpected payload");return{data:i,demo:!1}}catch{return{data:_,demo:!0}}finally{window.clearTimeout(s)}}const x=document.querySelector("#app");document.title=`${M} dashboard`;let u=A(),v="",b=!0,w=null;const y=new Map;function o(e,a=0){return e.toLocaleString(void 0,{maximumFractionDigits:a,minimumFractionDigits:a})}function C(e){const a=Math.floor(e/86400),l=Math.floor(e%86400/3600),s=Math.floor(e%3600/60);return`${a}d ${l}h ${s}m`}function p(e,a,l=0){const s=y.has(e),r=y.get(e)??a;return y.set(e,a),s&&r!==a&&queueMicrotask(()=>{const i=document.querySelector(`[data-anim="${e}"]`);if(!i)return;const t=performance.now(),n=c=>{const m=Math.min(1,(c-t)/520),g=1-(1-m)**3;i.textContent=o(r+(a-r)*g,l),m<1&&requestAnimationFrame(n)};requestAnimationFrame(n)}),o(s?r:a,l)}function D(e){if(e.length<2)return'<p class="muted">No gold history yet.</p>';const a=640,l=160,s=8,r=e.map(d=>d.price),i=Math.min(...r),t=Math.max(...r),n=Math.max(1,t-i),c=e.map((d,f)=>{const E=s+f/(e.length-1)*(a-s*2),L=l-s-(d.price-i)/n*(l-s*2);return[E,L]}),m=c.map((d,f)=>`${f?"L":"M"}${d[0].toFixed(1)} ${d[1].toFixed(1)}`).join(" "),g=`${m} L${c.at(-1)[0].toFixed(1)} ${l-s} L${c[0][0].toFixed(1)} ${l-s} Z`;return`<svg class="chart" viewBox="0 0 ${a} ${l}" preserveAspectRatio="none" aria-hidden="true">
    <defs><linearGradient id="fade" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#7ee0d0" stop-opacity="0.35"/><stop offset="1" stop-color="#7ee0d0" stop-opacity="0"/></linearGradient></defs>
    <path class="area" d="${g}"></path><path class="line" d="${m}"></path></svg>`}function F(e){const a=[...e.market.cities,...e.market.blackMarket],l=v.trim().toLowerCase();return l?a.filter(s=>`${s.item} ${s.market} ${s.side} ${s.trader??""}`.toLowerCase().includes(l)):a}function T(){if(!w)return;const e=w,a=e.characters.characters,l=a.reduce((t,n)=>t+n.silver,0),s=a.reduce((t,n)=>t+n.gold,0),r=a.reduce((t,n)=>t+n.inventoryValue,0),i=F(e);x.innerHTML=`
    <header class="top">
      <div class="brand">
        <img src="./mark.svg" alt="" />
        <div>
          <h1>${M}</h1>
          <p>Local server dashboard</p>
        </div>
      </div>
      <div class="tools">
        <span class="badge ${b?"demo":"live"}">${b?"Demo data":"Live"}</span>
        <span class="muted">${u}</span>
        <button type="button" id="settings">Settings</button>
      </div>
    </header>

    <section class="hero">
      <article class="card stat"><div class="label">Status</div><div class="value cyan">${e.status.online?"Online":"Offline"}</div><div class="hint">${e.status.rules} · ${e.status.serverBuild}</div></article>
      <article class="card stat"><div class="label">Uptime</div><div class="value">${C(e.status.uptimeSeconds)}</div><div class="hint">${e.status.maps} maps loaded</div></article>
      <article class="card stat"><div class="label">Players online</div><div class="value" data-anim="online">${p("online",e.status.playersOnline)}</div><div class="hint">${e.status.bots} bots in the world</div></article>
      <article class="card stat"><div class="label">Gold buy / sell</div><div class="value gold"><span data-anim="buy">${p("buy",e.exchange.buyPrice)}</span></div><div class="hint">Sell ${o(e.exchange.sellPrice)} silver</div></article>
    </section>

    <section class="grid">
      <article class="card">
        <h2>Wallet and inventory</h2>
        <div class="hero" style="grid-template-columns:repeat(3,minmax(0,1fr));margin:0 0 12px">
          <div class="stat"><div class="label">Silver</div><div class="value" data-anim="silver">${p("silver",l)}</div></div>
          <div class="stat"><div class="label">Gold</div><div class="value gold" data-anim="gold">${p("gold",s)}</div></div>
          <div class="stat"><div class="label">Bag value</div><div class="value cyan" data-anim="bags">${p("bags",r)}</div></div>
        </div>
        <div class="scroll wallet-scroll"><table>
          <tr><th>Character</th><th>Where</th><th class="num">Silver</th><th class="num">Gold</th><th class="num">Bag</th></tr>
          ${a.map(t=>`<tr><td>${t.name}${t.online?" · online":""}</td><td>${t.cluster}</td><td class="num">${o(t.silver)}</td><td class="num">${o(t.gold)}</td><td class="num">${o(t.inventoryValue)}</td></tr>`).join("")}
        </table></div>
      </article>

      <article class="card">
        <h2>Gold exchange</h2>
        ${D(e.exchange.history)}
        <div class="scroll"><table>
          <tr><th>Trade</th><th>Who</th><th class="num">Gold</th><th class="num">Silver</th></tr>
          ${e.exchange.recent.length?e.exchange.recent.map(t=>`<tr><td>${t.side}</td><td>${t.character}</td><td class="num">${o(t.gold)}</td><td class="num">${o(t.silver)}</td></tr>`).join(""):'<tr><td colspan="4" class="muted">No gold trades since the server started.</td></tr>'}
        </table></div>
      </article>

      <article class="card span-2">
        <h2>Market prices</h2>
        <input class="search" id="search" placeholder="Search item, city or trader" value="${v.replaceAll('"',"&quot;")}" />
        <div class="scroll market-scroll"><table>
          <tr><th>Market</th><th>Item</th><th>Side</th><th class="num">Price</th><th class="num">Qty</th></tr>
          ${i.map(t=>`<tr><td>${t.market}</td><td>${t.item} · Q${t.quality}</td><td>${t.side}</td><td class="num">${o(t.price)}</td><td class="num">${t.amount}</td></tr>`).join("")||'<tr><td colspan="5" class="muted">No matching quotes.</td></tr>'}
        </table></div>
      </article>

      <article class="card">
        <h2>Fame rankings</h2>
        <div class="scroll"><table>
          <tr><th>#</th><th>Name</th><th>Guild</th><th class="num">Fame</th></tr>
          ${e.rankings.rankings.map(t=>`<tr><td>${t.rank}</td><td>${t.name}</td><td>${t.guild||"—"}</td><td class="num">${o(t.fame)}</td></tr>`).join("")}
        </table></div>
      </article>

      <article class="card">
        <h2>Online now</h2>
        <div class="scroll"><table>
          <tr><th>Character</th><th>Cluster</th><th class="num">Fame</th></tr>
          ${e.players.players.length?e.players.players.map(t=>`<tr><td>${t.name}</td><td>${t.cluster}</td><td class="num">${o(t.fame)}</td></tr>`).join(""):'<tr><td colspan="3" class="muted">Nobody is in the world.</td></tr>'}
        </table></div>
      </article>

      <article class="card span-2">
        <h2>Gold shop</h2>
        <div class="shop">
          ${e.shop.offers.map(t=>`<article><h3>${t.title}</h3><p>${t.detail}</p><strong>${o(t.gold)} gold</strong></article>`).join("")||'<p class="muted">The local shop is off.</p>'}
        </div>
      </article>
    </section>
    <footer>Read-only view of this machine’s server. Demo data appears when the panel cannot be reached.</footer>
    <div class="scrim" id="scrim"></div>
    <aside class="drawer" id="drawer">
      <h2>Settings</h2>
      <p class="muted">The page tries this server URL first. If it is unreachable, the dashboard keeps showing labelled demo data.</p>
      <label>Server URL<input id="url" value="${u.replaceAll('"',"&quot;")}" /></label>
      <button type="button" id="save">Save and refresh</button>
    </aside>
  `,document.querySelector("#settings")?.addEventListener("click",()=>$(!0)),document.querySelector("#scrim")?.addEventListener("click",()=>$(!1)),document.querySelector("#save")?.addEventListener("click",()=>{const t=document.querySelector("#url");t&&(u=t.value.trim()||u,N(u),$(!1),S())}),document.querySelector("#search")?.addEventListener("input",t=>{v=t.target.value;const n=document.activeElement===t.target;if(T(),n){const c=document.querySelector("#search");c?.focus(),c?.setSelectionRange(v.length,v.length)}})}function $(e){document.querySelector("#drawer")?.classList.toggle("open",e),document.querySelector("#scrim")?.classList.toggle("open",e)}async function S(){const e=await P(u);w=e.data,b=e.demo,T()}S();window.setInterval(()=>{S()},O);
