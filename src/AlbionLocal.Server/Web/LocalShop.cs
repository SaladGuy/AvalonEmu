using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Web;

public sealed partial class WebPanel
{
    private static readonly ConcurrentDictionary<int, byte[]> ShopPngCache = new();

    private async Task<WebResponse> LocalShopImage(WebRequest request)
    {
        if (!IPAddress.IsLoopback(request.Remote) || !IPAddress.IsLoopback(_options.BindAddress)
            || !LocalStore.Enabled(_world)) return Text(404, "Local shop unavailable");
        const string prefix = "/shop/img/";
        const string suffix = ".png";
        var path = request.Path;
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith(suffix, StringComparison.Ordinal))
            return Text(404, "Not found");
        var idSpan = path.AsSpan(prefix.Length, path.Length - prefix.Length - suffix.Length);
        if (!int.TryParse(idSpan, out int offerId) || offerId <= 0)
            return Text(404, "Invalid offer");
        var offer = await OnWorld(() => LocalStore.Find(_world, offerId));
        if (offer is null) return Text(404, "Offer not found");
        byte[] png = ShopPngCache.GetOrAdd(offer.Id, _ => BuildShopCardPng(offer));
        return new WebResponse(200, "", "image/png") { Bytes = png, CacheControl = "public, max-age=3600" };
    }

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
            // Without a checkout ticket, ?offer=<id> opens the page on the tile that was clicked in game.
            if (chosen==0 && token.Length==0 && int.TryParse(request.Q("offer"),out int wanted) && LocalStore.Find(_world,wanted) is not null)
                chosen=wanted;
            return new WebResponse(200,RenderStore(_world,chosen,token,note))
            {
                // The panel default CSP (default-src 'none') blocks images, which showed every card as a broken image.
                ContentSecurityPolicy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'"
            };
        });
    }

    private static string RenderStore(World w,int selected,string token,string message)
    {
        var b=new StringBuilder(StoreTop);
        if (message.Length>0) b.Append($"<div class=note>{WebUtility.HtmlEncode(message)}</div>");
        if (LocalStore.Find(w,selected) is {} item)
        {
            if (token.Length>0)
                b.Append($"<form method=post action='/shop/confirm'><input type=hidden name=ticket value='{token}'><div><h2>{item.Title}</h2><p>{item.Detail}</p></div><button>Confirm for {item.Gold} gold</button><a href='/shop'>Cancel</a></form>");
            else
                b.Append($"<div class=note id='selected'><h2>{WebUtility.HtmlEncode(item.Title)}</h2><p>{WebUtility.HtmlEncode(item.Detail)}</p><p>{item.Gold} gold &nbsp; / &nbsp; buy in game chat:</p><code>.shop buy {item.Id}</code></div>");
        }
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
                b.Append($"<article><header><span>NO. {o.Id:00}</span><strong>{o.Gold} gold</strong></header><img src='/shop/img/{o.Id}.png' alt='{WebUtility.HtmlEncode(o.Title)}' width='96' height='96'><h3>{WebUtility.HtmlEncode(o.Title)}</h3><p>{WebUtility.HtmlEncode(o.Detail)}</p><code>.shop buy {o.Id}</code></article>");
            }
            b.Append("</div></section>");
        }
        return b.Append("<footer>Local server only &nbsp; / &nbsp; No real payments</footer></main></body></html>").ToString();
    }

    private static byte[] BuildShopCardPng(LocalStore.Offer o)
    {
        const int W = 256, H = 256;
        var rgb = new byte[W * H * 3];
        var (ar, ag, ab) = AccentOf(o);

        // Background gradient with subtle center glow.
        for (int y = 0; y < H; y++)
        {
            double ty = y / (double)(H - 1);
            for (int x = 0; x < W; x++)
            {
                double dx = (x - W / 2.0) / (W / 2.0);
                double dy = (y - H / 2.0) / (H / 2.0);
                double glow = Math.Max(0, 1.0 - Math.Sqrt(dx * dx + dy * dy)) * 0.28;
                byte r = Clamp((int)(18 + 14 * ty + ar * glow));
                byte g = Clamp((int)(25 + 16 * ty + ag * glow));
                byte b = Clamp((int)(32 + 18 * ty + ab * glow));
                int idx = (y * W + x) * 3;
                rgb[idx] = r; rgb[idx + 1] = g; rgb[idx + 2] = b;
            }
        }

        // Double border frame in the tier/category accent color.
        DrawRectOutline(rgb, W, H, 10, 10, W - 20, H - 20, 3, ar, ag, ab);
        DrawRectOutline(rgb, W, H, 18, 18, W - 36, H - 36, 1, (byte)(ar / 2), (byte)(ag / 2), (byte)(ab / 2));

        // Category/item emblem in the center.
        DrawEmblem(rgb, W, H, o, ar, ag, ab);

        // Encode uncompressed-filter-0 RGB scanlines into a standard PNG.
        var raw = new byte[H * (1 + W * 3)];
        for (int y = 0; y < H; y++)
        {
            int dst = y * (1 + W * 3);
            raw[dst] = 0;
            Buffer.BlockCopy(rgb, y * W * 3, raw, dst + 1, W * 3);
        }
        using var zms = new MemoryStream();
        using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(raw, 0, raw.Length);
        byte[] idat = zms.ToArray();

        using var png = new MemoryStream(idat.Length + 128);
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), W);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), H);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WritePngChunk(png, "IHDR"u8, ihdr);
        WritePngChunk(png, "IDAT"u8, idat);
        WritePngChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static (byte R, byte G, byte B) AccentOf(LocalStore.Offer o)
    {
        if (o.PremiumDays > 0) return (243, 192, 107);
        if (o.VanityId >= 0) return (186, 120, 240);
        if (o.Item.StartsWith("T3_", StringComparison.Ordinal)) return (88, 174, 232);
        if (o.Item.StartsWith("T4_", StringComparison.Ordinal)) return (74, 194, 160);
        if (o.Item.StartsWith("T5_", StringComparison.Ordinal)) return (224, 92, 92);
        if (o.Item.StartsWith("T6_", StringComparison.Ordinal)) return (235, 146, 62);
        if (o.Item.StartsWith("T7_", StringComparison.Ordinal)) return (236, 202, 86);
        if (o.Item.StartsWith("T8_", StringComparison.Ordinal)) return (245, 232, 185);
        return (233, 187, 115);
    }

    private static void DrawEmblem(byte[] rgb, int w, int h, LocalStore.Offer o, byte ar, byte ag, byte ab)
    {
        int cx = w / 2, cy = h / 2;
        // Backing medallion ring.
        DrawCircle(rgb, w, h, cx, cy, 68, 22, 30, 38);
        DrawRing(rgb, w, h, cx, cy, 68, 63, ar, ag, ab);

        if (o.PremiumDays > 0)
        {
            // Royal crown.
            FillRect(rgb, w, h, cx - 36, cy + 10, 72, 18, ar, ag, ab);
            DrawTriangle(rgb, w, h, cx - 36, cy + 10, cx - 28, cy - 26, cx - 10, cy + 10, ar, ag, ab);
            DrawTriangle(rgb, w, h, cx - 14, cy + 10, cx, cy - 36, cx + 14, cy + 10, ar, ag, ab);
            DrawTriangle(rgb, w, h, cx + 10, cy + 10, cx + 28, cy - 26, cx + 36, cy + 10, ar, ag, ab);
        }
        else if (o.VanityId >= 0)
        {
            // Four-point cosmetic star.
            DrawTriangle(rgb, w, h, cx, cy - 46, cx - 14, cy, cx + 14, cy, ar, ag, ab);
            DrawTriangle(rgb, w, h, cx, cy + 46, cx - 14, cy, cx + 14, cy, ar, ag, ab);
            DrawTriangle(rgb, w, h, cx - 46, cy, cx, cy - 14, cx, cy + 14, ar, ag, ab);
            DrawTriangle(rgb, w, h, cx + 46, cy, cx, cy - 14, cx, cy + 14, ar, ag, ab);
        }
        else if (o.Category == 2)
        {
            // Mount horseshoe / crest.
            DrawRing(rgb, w, h, cx, cy - 2, 38, 24, ar, ag, ab);
            FillRect(rgb, w, h, cx - 14, cy + 14, 28, 28, 22, 30, 38);
            DrawCircle(rgb, w, h, cx, cy - 6, 10, 245, 228, 175);
        }
        else if (o.Category == 3)
        {
            // Supplies flask / pack.
            DrawCircle(rgb, w, h, cx, cy + 12, 28, ar, ag, ab);
            FillRect(rgb, w, h, cx - 10, cy - 34, 20, 26, ar, ag, ab);
            FillRect(rgb, w, h, cx - 16, cy - 40, 32, 8, 245, 228, 175);
        }
        else
        {
            // Equipment blade / shield emblem.
            DrawThickLine(rgb, w, h, cx - 32, cy + 32, cx + 34, cy - 34, 7, 235, 240, 245);
            DrawThickLine(rgb, w, h, cx - 28, cy + 8, cx - 8, cy + 28, 5, ar, ag, ab);
            DrawCircle(rgb, w, h, cx - 34, cy + 34, 7, ar, ag, ab);
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    private static void SetPixel(byte[] rgb, int w, int h, int x, int y, byte r, byte g, byte b)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
        int i = (y * w + x) * 3;
        rgb[i] = r; rgb[i + 1] = g; rgb[i + 2] = b;
    }

    private static void FillRect(byte[] rgb, int w, int h, int x0, int y0, int rw, int rh, byte r, byte g, byte b)
    {
        for (int y = y0; y < y0 + rh; y++)
            for (int x = x0; x < x0 + rw; x++)
                SetPixel(rgb, w, h, x, y, r, g, b);
    }

    private static void DrawRectOutline(byte[] rgb, int w, int h, int x0, int y0, int rw, int rh, int t, byte r, byte g, byte b)
    {
        FillRect(rgb, w, h, x0, y0, rw, t, r, g, b);
        FillRect(rgb, w, h, x0, y0 + rh - t, rw, t, r, g, b);
        FillRect(rgb, w, h, x0, y0, t, rh, r, g, b);
        FillRect(rgb, w, h, x0 + rw - t, y0, t, rh, r, g, b);
    }

    private static void DrawCircle(byte[] rgb, int w, int h, int cx, int cy, int rad, byte r, byte g, byte b)
    {
        int r2 = rad * rad;
        for (int y = cy - rad; y <= cy + rad; y++)
            for (int x = cx - rad; x <= cx + rad; x++)
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= r2)
                    SetPixel(rgb, w, h, x, y, r, g, b);
    }

    private static void DrawRing(byte[] rgb, int w, int h, int cx, int cy, int outer, int inner, byte r, byte g, byte b)
    {
        int o2 = outer * outer, i2 = inner * inner;
        for (int y = cy - outer; y <= cy + outer; y++)
            for (int x = cx - outer; x <= cx + outer; x++)
            {
                int d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                if (d2 <= o2 && d2 >= i2) SetPixel(rgb, w, h, x, y, r, g, b);
            }
    }

    private static void DrawThickLine(byte[] rgb, int w, int h, int x0, int y0, int x1, int y1, int rad, byte r, byte g, byte b)
    {
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        for (int i = 0; i <= steps; i++)
        {
            int x = steps == 0 ? x0 : x0 + (x1 - x0) * i / steps;
            int y = steps == 0 ? y0 : y0 + (y1 - y0) * i / steps;
            DrawCircle(rgb, w, h, x, y, rad, r, g, b);
        }
    }

    private static void DrawTriangle(byte[] rgb, int w, int h, int x0, int y0, int x1, int y1, int x2, int y2, byte r, byte g, byte b)
    {
        int minX = Math.Min(x0, Math.Min(x1, x2)), maxX = Math.Max(x0, Math.Max(x1, x2));
        int minY = Math.Min(y0, Math.Min(y1, y2)), maxY = Math.Max(y0, Math.Max(y1, y2));
        static int Edge(int ax, int ay, int bx, int by, int px, int py) => (px - ax) * (by - ay) - (py - ay) * (bx - ax);
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                int e0 = Edge(x0, y0, x1, y1, x, y);
                int e1 = Edge(x1, y1, x2, y2, x, y);
                int e2 = Edge(x2, y2, x0, y0, x, y);
                if ((e0 >= 0 && e1 >= 0 && e2 >= 0) || (e0 <= 0 && e1 <= 0 && e2 <= 0))
                    SetPixel(rgb, w, h, x, y, r, g, b);
            }
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(type);
        s.Write(data);
        uint crc = PngCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        s.Write(len);
    }

    private static uint PngCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in type) c = UpdateCrc(c, b);
        foreach (byte b in data) c = UpdateCrc(c, b);
        return c ^ 0xFFFFFFFFu;

        static uint UpdateCrc(uint crc, byte b)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            return crc;
        }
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
article p{font-size:14px}article img{width:96px;height:96px;border-radius:8px;margin:18px 0 14px;display:block}
code{display:block;color:#a6e2cd;background:#101b1e;padding:10px 12px;border-radius:5px;user-select:all;cursor:text;margin-top:auto}
.note,form{background:#223a37;margin:20px 0;padding:16px}form h2{margin:0 0 8px}form p{margin:0}button{background:#f2c47e;color:#292014;padding:12px 18px;font:600 16px system-ui;border:0;border-radius:6px;cursor:pointer}
button:hover{background:#ffdfaa}footer{margin-top:42px;border-top:1px solid #364947}
</style></head><body><main><aside>AVALON &nbsp; / &nbsp; LOCAL PVE<a href="/">Server status</a></aside>
<h1>Gold store</h1><p>Use your character’s gold. Select a command below, copy it and paste it into game chat to buy that item. Check your balance and bag space first.</p>
""";
}
