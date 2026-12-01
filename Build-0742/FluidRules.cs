using System.Collections.Generic;

// Regras de liquido no estilo do Minecraft, sem depender do jogo (testavel fora dele).
// - Fonte: agua/lava parada (a do mapa, a do balde). Nunca some sozinha.
// - Corrente: nivel 1..7 (8 = cheia). Existe so enquanto e sustentada:
//     queda de cima -> cheia; senao maior nivel entre os vizinhos laterais - queda
//     (agua perde 1 por bloco, lava 2). Sem sustentacao, some. Cortar a fonte seca tudo.
// - Espalha: primeiro para baixo (queda). Corrente sobre buraco so desce; fonte
//   tambem espalha para os lados. Para os lados, vai na direcao do declive mais
//   proximo (ate 4 blocos para agua, 2 para lava); sem declive, para todos os lados.
// - Fonte infinita (agua): corrente com 2 fontes vizinhas e chao firme vira fonte.
// - Lava encostando na agua: fonte vira obsidiana, corrente vira pedra.
internal enum CellKind : byte { Wall, Air, Liquid }

internal struct Cell
{
    public CellKind Kind;
    public byte Liquid;   // 0 agua, 1 lava, 2 pantano
    public bool Source;
    public bool Falling;
    public byte Level;    // corrente: 1..8 (8 = cheia/queda); fonte: 8

    public static readonly Cell Wall = new Cell { Kind = CellKind.Wall };
    public static readonly Cell Air = new Cell { Kind = CellKind.Air };

    public static Cell SourceOf(byte liquid) =>
        new Cell { Kind = CellKind.Liquid, Liquid = liquid, Source = true, Level = 8 };

    public static Cell Flow(byte liquid, int level, bool falling) =>
        new Cell { Kind = CellKind.Liquid, Liquid = liquid, Level = (byte)level, Falling = falling };

    public bool Is(byte liquid) => Kind == CellKind.Liquid && Liquid == liquid;

    public int Amount => Source || Falling ? 8 : Level;

    public bool SameAs(Cell o) =>
        Kind == o.Kind && Liquid == o.Liquid && Source == o.Source && Falling == o.Falling && Level == o.Level;
}

internal interface IFluidWorld
{
    Cell Get(int x, int y, int z);
    void Set(int x, int y, int z, Cell cell);           // agenda o tick do bloco escrito
    void Harden(int x, int y, int z, bool obsidian);    // lava vira obsidiana/pedra
    void Wake(int x, int y, int z);                     // agenda o tick sem escrever
    int Now { get; }
}

internal static class FluidRules
{
    public const int Max = 8;
    public const byte Water = 0, Lava = 1, Swamp = 2;

    private static readonly int[] SideX = { 1, 0, -1, 0 };
    private static readonly int[] SideZ = { 0, 1, 0, -1 };
    public static int StatSpread, StatDecay, StatSources;

    public static long Key(int x, int y, int z) =>
        ((long)(x & 0x3FFFFF) << 42) | ((long)(y & 0xFFFFF) << 22) | (long)(z & 0x3FFFFF);

    private static int Drop(byte liquid) => liquid == Lava ? 2 : 1;
    private static int SlopeReach(byte liquid) => liquid == Lava ? 2 : 4;

    public static void Step(IFluidWorld w, int x, int y, int z, bool randomTick)
    {
        // Como no Minecraft, liquido nao tem tick aleatorio: so reage a mudancas.
        if (randomTick)
            return;
        Cell c = w.Get(x, y, z);
        if (c.Kind != CellKind.Liquid)
            return;

        if (c.Liquid == Lava)
        {
            if (LavaMeetsWater(w, x, y, z))
            {
                w.Harden(x, y, z, c.Source);
                WakeAround(w, x, y, z);
                return;
            }
        }
        else
        {
            WakeLavaAround(w, x, y, z);
        }

        if (!c.Source)
        {
            Cell next = NewState(w, c.Liquid, x, y, z);
            if (next.Kind != CellKind.Liquid)
            {
                StatDecay++;
                w.Set(x, y, z, Cell.Air);
                WakeAround(w, x, y, z);
                return;
            }
            if (!next.SameAs(c))
            {
                if (next.Source) StatSources++;
                else StatDecay++;
                w.Set(x, y, z, next);
                WakeAround(w, x, y, z);
                return;
            }
        }
        Spread(w, c, x, y, z);
    }

    // Nivel que uma corrente deve ter agora (FlowingFluid.getNewLiquid).
    private static Cell NewState(IFluidWorld w, byte liquid, int x, int y, int z)
    {
        int best = 0, sources = 0;
        for (int d = 0; d < 4; d++)
        {
            Cell n = w.Get(x + SideX[d], y, z + SideZ[d]);
            if (!n.Is(liquid))
                continue;
            if (n.Source)
                sources++;
            best = System.Math.Max(best, n.Amount);
        }
        if (liquid == Water && sources >= 2)
        {
            Cell below = w.Get(x, y - 1, z);
            if (below.Kind == CellKind.Wall || (below.Is(liquid) && below.Source))
                return Cell.SourceOf(liquid);
        }
        if (w.Get(x, y + 1, z).Is(liquid))
            return Cell.Flow(liquid, Max, true);
        int level = best - Drop(liquid);
        return level > 0 ? Cell.Flow(liquid, level, false) : Cell.Air;
    }

    private static bool CanEnter(Cell target, byte liquid) =>
        target.Kind == CellKind.Air || (target.Is(liquid) && !target.Source);

    private static void Spread(IFluidWorld w, Cell c, int x, int y, int z)
    {
        Cell below = w.Get(x, y - 1, z);
        if (c.Liquid == Lava && below.Kind == CellKind.Liquid && below.Liquid != Lava)
        {
            // Lava descendo sobre agua: vira pedra.
            w.Harden(x, y - 1, z, false);
            WakeAround(w, x, y - 1, z);
            return;
        }
        if (CanEnter(below, c.Liquid))
        {
            if (!(below.Is(c.Liquid) && below.Falling))
            {
                StatSpread++;
                w.Set(x, y - 1, z, Cell.Flow(c.Liquid, Max, true));
            }
            if (!c.Source)
                return;   // corrente sobre buraco so desce
        }
        else if (below.Is(c.Liquid) && !c.Source)
        {
            return;       // corrente sobre o proprio liquido nao espalha para os lados
        }

        int next = c.Amount - Drop(c.Liquid);
        if (next <= 0)
            return;

        int mask = SpreadDirections(w, c.Liquid, x, y, z);
        for (int d = 0; d < 4; d++)
        {
            if ((mask & (1 << d)) == 0)
                continue;
            int nx = x + SideX[d], nz = z + SideZ[d];
            Cell n = w.Get(nx, y, nz);
            if (n.Kind == CellKind.Air || (n.Is(c.Liquid) && !n.Source && !n.Falling && n.Level < next))
            {
                StatSpread++;
                w.Set(nx, y, nz, Cell.Flow(c.Liquid, next, false));
            }
        }
    }

    // Direcoes com o caminho mais curto ate um buraco (FlowingFluid.getSpread).
    private static int SpreadDirections(IFluidWorld w, byte liquid, int x, int y, int z)
    {
        int bestDist = int.MaxValue, mask = 0, open = 0;
        for (int d = 0; d < 4; d++)
        {
            int nx = x + SideX[d], nz = z + SideZ[d];
            if (!CanEnter(w.Get(nx, y, nz), liquid))
                continue;
            open |= 1 << d;
            int dist = IsHole(w, liquid, nx, y, nz) ? 0 : SlopeDistance(w, liquid, nx, y, nz, 1, (d + 2) & 3);
            if (dist < bestDist) { bestDist = dist; mask = 1 << d; }
            else if (dist == bestDist) mask |= 1 << d;
        }
        return bestDist >= 1000 ? open : mask;
    }

    private static bool IsHole(IFluidWorld w, byte liquid, int x, int y, int z)
    {
        Cell below = w.Get(x, y - 1, z);
        return below.Kind == CellKind.Air || below.Is(liquid);
    }

    private static int SlopeDistance(IFluidWorld w, byte liquid, int x, int y, int z, int depth, int from)
    {
        int best = 1000;
        for (int d = 0; d < 4; d++)
        {
            if (d == from)
                continue;
            int nx = x + SideX[d], nz = z + SideZ[d];
            if (!CanEnter(w.Get(nx, y, nz), liquid))
                continue;
            if (IsHole(w, liquid, nx, y, nz))
                return depth;
            if (depth < SlopeReach(liquid))
                best = System.Math.Min(best, SlopeDistance(w, liquid, nx, y, nz, depth + 1, (d + 2) & 3));
        }
        return best;
    }

    // Lava reage com agua em qualquer lado menos embaixo (como no Minecraft).
    private static bool LavaMeetsWater(IFluidWorld w, int x, int y, int z)
    {
        for (int d = 0; d < 5; d++)
        {
            Neighbor(d, x, y, z, out int nx, out int ny, out int nz);
            Cell n = w.Get(nx, ny, nz);
            if (n.Kind == CellKind.Liquid && n.Liquid != Lava)
                return true;
        }
        return false;
    }

    private static void WakeLavaAround(IFluidWorld w, int x, int y, int z)
    {
        for (int d = 0; d < 6; d++)
        {
            Neighbor(d, x, y, z, out int nx, out int ny, out int nz);
            if (w.Get(nx, ny, nz).Is(Lava))
                w.Wake(nx, ny, nz);
        }
    }

    // Acorda os liquidos em volta (como a notificacao de vizinhos do Minecraft).
    public static void WakeAround(IFluidWorld w, int x, int y, int z)
    {
        for (int d = 0; d < 6; d++)
        {
            Neighbor(d, x, y, z, out int nx, out int ny, out int nz);
            if (w.Get(nx, ny, nz).Kind == CellKind.Liquid)
                w.Wake(nx, ny, nz);
        }
    }

    // d: 0 +x, 1 -x, 2 +z, 3 -z, 4 +y, 5 -y
    private static void Neighbor(int d, int x, int y, int z, out int nx, out int ny, out int nz)
    {
        nx = x; ny = y; nz = z;
        switch (d)
        {
            case 0: nx++; break;
            case 1: nx--; break;
            case 2: nz++; break;
            case 3: nz--; break;
            case 4: ny++; break;
            default: ny--; break;
        }
    }
}
