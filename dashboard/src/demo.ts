import type { Overview } from "./types";

const now = Date.now();

export const DEMO: Overview = {
  status: {
    online: true,
    playersOnline: 1,
    bots: 4,
    maps: 18,
    uptimeSeconds: 16_420,
    startedUtc: new Date(now - 16_420_000).toISOString(),
    serverBuild: "demo",
    clientBuild: "local",
    rules: "Pve",
    localEconomy: true,
    localShop: true,
    simulatedMarkets: true,
    blackMarket: true,
  },
  players: {
    count: 1,
    players: [{ name: "Rowan", cluster: "0000", silver: 184_220, gold: 246, fame: 91_440 }],
  },
  characters: {
    characters: [
      { name: "Rowan", cluster: "0000", online: true, silver: 184_220, gold: 246, fame: 91_440, inventoryValue: 38_640 },
      { name: "Ash", cluster: "1000", online: false, silver: 42_110, gold: 18, fame: 22_080, inventoryValue: 9_870 },
    ],
  },
  exchange: {
    enabled: true,
    buyPrice: 5_042,
    sellPrice: 4_941,
    history: Array.from({ length: 24 }, (_, i) => ({
      at: now - (23 - i) * 3_600_000,
      price: 4980 + Math.round(Math.sin(i / 3) * 48 + i * 1.4),
    })),
    recent: [
      { at: now - 180_000, character: "Rowan", side: "buy", gold: 4, silver: 20_168 },
      { at: now - 920_000, character: "Rowan", side: "sell", gold: 2, silver: 9_882 },
      { at: now - 2_400_000, character: "Ash", side: "buy", gold: 1, silver: 5_010 },
    ],
  },
  rankings: {
    enabled: true,
    rankings: [
      { rank: 1, name: "Rowan", fame: 91_440, guild: "Night Ledger" },
      { rank: 2, name: "Ash", fame: 22_080, guild: "" },
      { rank: 3, name: "Mira", fame: 14_600, guild: "Night Ledger" },
      { rank: 4, name: "Borin", fame: 9_220, guild: "" },
    ],
  },
  market: {
    simulated: true,
    cities: [
      { location: "0000", market: "Thetford", item: "T4_ORE", quality: 1, side: "sell", price: 186, amount: 42, trader: "NPC Alder" },
      { location: "0000", market: "Thetford", item: "T4_ORE", quality: 1, side: "buy", price: 142, amount: 60, trader: "NPC Mira" },
      { location: "1000", market: "Lymhurst", item: "T5_WOOD", quality: 1, side: "sell", price: 410, amount: 28, trader: "NPC Rowan" },
      { location: "2000", market: "Bridgewatch", item: "T4_MAIN_SWORD", quality: 3, side: "sell", price: 18_400, amount: 1, trader: "NPC Elin" },
      { location: "3004", market: "Martlock", item: "T6_METALBAR", quality: 1, side: "buy", price: 1_120, amount: 16, trader: "NPC Tomas" },
      { location: "4000", market: "Fort Sterling", item: "T4_HIDE", quality: 1, side: "sell", price: 204, amount: 55, trader: "NPC Vera" },
      { location: "3003", market: "Caerleon", item: "T5_BAG", quality: 2, side: "sell", price: 22_800, amount: 1, trader: "NPC Kira" },
    ],
    blackMarket: [
      { location: "BM:3003", market: "Black Market", item: "T4_MAIN_SWORD", quality: 1, side: "buy", price: 1_920, amount: 12, trader: "NPC Rook" },
      { location: "BM:3003", market: "Black Market", item: "T6_ARMOR_PLATE_SET1", quality: 3, side: "buy", price: 14_400, amount: 4, trader: "NPC Bran" },
    ],
  },
  shop: {
    enabled: true,
    categories: ["Featured", "Equipment", "Mounts", "Supplies", "Premium", "Cosmetics"],
    offers: [
      { id: 1, category: "Equipment", title: "Vanguard sword", item: "T4_MAIN_SWORD", count: 1, quality: 3, gold: 6, detail: "T4 sword, outstanding quality" },
      { id: 5, category: "Mounts", title: "Riding horse", item: "T3_MOUNT_HORSE", count: 1, quality: 1, gold: 6, detail: "T3 saddle mount" },
      { id: 8, category: "Supplies", title: "Field medicine", item: "T4_POTION_HEAL", count: 10, quality: 1, gold: 4, detail: "10 T4 healing potions" },
      { id: 23, category: "Premium", title: "30 Days Premium", item: "", count: 1, quality: 1, gold: 3750, detail: "30 days of Premium status" },
      { id: 12, category: "Equipment", title: "Master's blade", item: "T6_MAIN_SWORD", count: 1, quality: 4, gold: 50, detail: "T6 sword, excellent quality" },
      { id: 7, category: "Mounts", title: "Direwolf", item: "T6_MOUNT_DIREWOLF", count: 1, quality: 1, gold: 120, detail: "T6 swift mount" },
    ],
  },
};
