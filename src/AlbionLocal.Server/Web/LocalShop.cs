using System.Net;
using System.Text;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Web;

public sealed partial class WebPanel
{
    private async Task<WebResponse> LocalShop(WebRequest request)
    {
        if (!IPAddress.IsLoopback(request.Remote) || !IPAddress.IsLoopback(_options.BindAddress)
            || !LocalStore.Enabled(_world)) return Text(404,"Local shop unavailable");
        bool buy=request.Method=="POST";
        var token=buy?request.F("ticket"):request.Q("ticket");
        if (token.Length!=0 && (token.Length!=48 || !token.All(char.IsAsciiHexDigit))) return Text(400,"Invalid selection");
        if (buy && (token.Length==0 || !request.Headers.TryGetValue("Host",out var host) || host!=$"127.0.0.1:{EndPoint.Port}"))
            return Text(403,"Open this item from the game again.");
        return await OnWorld(()=>
        {
            string note="";
            int chosen=0;
            if (token.Length!=0)
            {
                var player=_world.Maps.Maps.SelectMany(m=>m.Players.Values).FirstOrDefault(p=>p.Session.PendingOffer(token,false)>0);
                if (player==null) return Text(410,"Selection expired or used. Reopen the offer in game.");
                chosen=player.Session.PendingOffer(token,buy);
                if (buy)
                {
                    bool ok=LocalStore.Buy(player,chosen,out note);
                    player.Session.LocalNotice(note,!ok);
                    chosen=0;
                }
                else note=$"{player.Character.Name}  /  {player.Character.Gold/Pricing.A7m:N0} gold available";
            }
            return new WebResponse(200,RenderStore(_world,chosen,token,note));
        });
    }

    private static string RenderStore(World w,int selected,string token,string message)
    {
        var b=new StringBuilder(StoreTop);
        if (message.Length>0) b.Append($"<div class=note>{WebUtility.HtmlEncode(message)}</div>");
        if (LocalStore.Find(w,selected) is {} item)
            b.Append($"<form method=post action='/shop/confirm'><input type=hidden name=ticket value='{token}'><div><h2>{item.Title}</h2><p>{item.Detail}</p></div><button>Confirm for {item.Gold} gold</button><a href='/shop'>Cancel</a></form>");
        b.Append("<nav>");
        for (int i=1;i<LocalStore.Categories.Length;i++)
            if (LocalStore.Catalog(w,i).Any())
                b.Append($"<a href='#{LocalStore.Categories[i].ToLowerInvariant()}'>{LocalStore.Categories[i]}</a>");
        b.Append("</nav>");
        for (int i=1;i<LocalStore.Categories.Length;i++)
        {
            var offers=LocalStore.Catalog(w,i).ToArray();
            if (offers.Length==0) continue;
            var section=LocalStore.Categories[i];
            b.Append($"<section id='{section.ToLowerInvariant()}'><h2>{section} <small>{offers.Length:00}</small></h2><div class=grid>");
            foreach(var o in offers)
            {
                var art=o.Id switch {
                    1 or 12 => "M8 40L38 10L50 6L46 18L16 48M7 31L25 49M15 42L6 51",
                    2 => "M10 6Q54 15 48 48L10 6M8 47L47 8M35 9L47 8L46 20",
                    3 => "M8 9L20 6Q28 22 36 6L48 9L44 25L40 22L40 46L28 50L16 46L16 22L12 25ZM16 23L28 30L40 23",
                    4 => "M18 17Q18 4 28 4Q38 4 38 17M10 19L10 46Q28 52 46 46V19Q28 12 10 19ZM10 19L28 32L46 19M28 30V38",
                    5 or 6 or 7 => "M13 49Q30 41 28 26L12 33L6 27L13 18L21 12L19 5L30 10L38 6L36 14Q50 22 47 49ZM20 20L22 20M36 14L37 29",
                    8 => "M21 5H35V12H21ZM24 12V21C0 32 12 51 28 51S56 32 32 21V12M13 32Q28 39 43 32",
                    9 => "M5 26H51Q48 48 28 48Q8 48 5 26ZM16 18C23 13 12 11 19 5M29 18C35 13 24 11 31 5M41 18Q38 13 43 9",
                    10 => "M5 10Q19 6 28 14Q37 6 51 10V44Q40 40 28 48Q16 40 5 44ZM28 14V48M11 20L21 22M35 22L44 20",
                    _ => "M5 34L14 12L29 5L44 17L51 39L25 51ZM14 12L25 51L44 17L19 25L5 34"
                };
                b.Append($"<article><header><span>NO. {o.Id:00}</span><strong>{o.Gold} gold</strong></header><svg aria-hidden='true' viewBox='0 0 56 56'><path d='{art}'/></svg><h3>{o.Title}</h3><p>{o.Detail}</p><code>.shop buy {o.Id}</code></article>");
            }
            b.Append("</div></section>");
        }
        return b.Append("<footer>Local server only &nbsp; / &nbsp; No real payments</footer></main></body></html>").ToString();
    }

    private const string StoreTop="""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Avalon local store</title><style>
*{box-sizing:border-box}body{background:#10191c;color:#f4eedc;font:16px/1.5 system-ui,sans-serif;margin:0}
main{width:min(1120px,91vw);margin:auto}aside,nav,header,form{display:flex;align-items:center;gap:18px;flex-wrap:wrap}
aside,header{justify-content:space-between}aside,footer{padding:24px 0;color:#9eb4af;font-size:13px;letter-spacing:1px}
aside{border-bottom:1px solid #354442}a{color:#c3ddd7;text-underline-offset:5px}a:hover{color:#fff}
h1,h2,h3{font:normal clamp(42px,6vw,72px)/1.07 Georgia,serif;margin:38px 0 14px}h2{font-size:30px}
h3{font-size:25px;margin:6px 0}p{color:#bfd0cb;margin:0 0 16px;max-width:660px}
nav a,.note,form{border:1px solid #455552;padding:9px 16px;border-radius:6px;text-decoration:none}
nav{margin:28px 0;gap:10px}small,header{font:12px system-ui;letter-spacing:1.2px;color:#a8bebb}
strong,small{color:#f3c06b}small{vertical-align:middle}strong{font-size:15px;letter-spacing:0}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,235px),1fr));gap:14px}
article{border:1px solid #364947;border-radius:10px;padding:20px;background:#1a282b;display:flex;flex-direction:column}
article p{font-size:14px}svg{width:64px;stroke:#e9bb73;stroke-width:2;fill:none;stroke-linejoin:round;stroke-linecap:round;margin:28px 0 20px}
code{display:block;color:#a6e2cd;background:#101b1e;padding:10px 12px;border-radius:5px;user-select:all;cursor:text;margin-top:auto}
.note,form{background:#223a37;margin:20px 0;padding:16px}form h2{margin:0 0 8px}form p{margin:0}button{background:#f2c47e;color:#292014;padding:12px 18px;font:600 16px system-ui;border:0;border-radius:6px;cursor:pointer}
button:hover{background:#ffdfaa}footer{margin-top:42px;border-top:1px solid #364947}
</style></head><body><main><aside>AVALON &nbsp; / &nbsp; LOCAL PVE<a href="/">Server status</a></aside>
<h1>Gold store</h1><p>Use your character’s gold. Select a command below, copy it and paste it into game chat to buy that item. Check your balance and bag space first.</p>
""";
}
