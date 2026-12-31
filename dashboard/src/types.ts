export type Status = {
  online: boolean;
  playersOnline: number;
  bots: number;
  maps: number;
  uptimeSeconds: number;
  startedUtc: string;
  serverBuild: string;
  clientBuild: string;
  rules: string;
  localEconomy: boolean;
  localShop: boolean;
  simulatedMarkets: boolean;
  blackMarket: boolean;
};

export type PlayerRow = {
  name: string;
  cluster: string;
  silver: number;
  gold: number;
  fame: number;
};

export type CharacterRow = {
  name: string;
  cluster: string;
  online: boolean;
  silver: number;
  gold: number;
  fame: number;
  inventoryValue: number;
};

export type Exchange = {
  enabled: boolean;
  buyPrice: number;
  sellPrice: number;
  history: { at: number; price: number }[];
  recent: { at: number; character: string; side: string; gold: number; silver: number }[];
};

export type Ranking = { rank: number; name: string; fame: number; guild: string };

export type MarketRow = {
  location: string;
  market: string;
  item: string;
  quality: number;
  side: string;
  price: number;
  amount: number;
  trader?: string;
};

export type ShopOffer = {
  id: number;
  category: string;
  title: string;
  item: string;
  count: number;
  quality: number;
  gold: number;
  detail: string;
};

export type Overview = {
  status: Status;
  players: { count: number; players: PlayerRow[] };
  characters: { characters: CharacterRow[] };
  exchange: Exchange;
  rankings: { enabled: boolean; rankings: Ranking[] };
  market: { simulated: boolean; cities: MarketRow[]; blackMarket: MarketRow[] };
  shop: { enabled: boolean; categories: string[]; offers: ShopOffer[] };
};
