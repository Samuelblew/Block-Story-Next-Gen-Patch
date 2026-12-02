using System.IO;
using System.IO.Compression;

// Cache das amostras de cada secao em BepInEx/cache/horizonte/<mundo>. Gerar
// terreno distante e caro; reabrir o mundo deve ser quase instantaneo.
// O carimbo cobre as edicoes salvas dentro da secao, e a versao do
// Assembly-CSharp invalida tudo quando o jogo atualiza o gerador.
internal sealed class HorizonCache
{
    private const int Magic = 0x5A485342; // "BSHZ"
    // 3: arvores nos niveis grossos e estruturas do gerador.
    private const int Version = 11; // 11: so agua comum usa o modelo de agua; lava/acido/pantano com textura e brilho. // 10: fundo debaixo da agua (refracao); 9: luz do ar acima da coluna

    private readonly string root;
    private readonly byte[] gameVersion;

    public HorizonCache(string root, System.Guid gameVersion)
    {
        this.root = root;
        this.gameVersion = gameVersion.ToByteArray();
    }

    private string PathOf(int level, int sx, int sz)
    {
        return Path.Combine(root, "L" + level, sx + "_" + sz + ".bhz");
    }

    public bool TryLoad(int level, int sx, int sz, long stamp, HorizonColumn[] grid)
    {
        string path = PathOf(level, sx, sz);
        try
        {
            if (!File.Exists(path))
                return false;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file))
            {
                if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
                    return false;
                byte[] version = reader.ReadBytes(16);
                for (int i = 0; i < 16; i++)
                {
                    if (version[i] != gameVersion[i])
                        return false;
                }
                if (reader.ReadInt32() != level || reader.ReadInt32() != sx || reader.ReadInt32() != sz)
                    return false;
                if (reader.ReadInt64() != stamp || reader.ReadInt32() != grid.Length)
                    return false;
                using (var inflate = new DeflateStream(file, CompressionMode.Decompress, true))
                using (var body = new BinaryReader(inflate))
                {
                    for (int i = 0; i < grid.Length; i++)
                    {
                        grid[i] = new HorizonColumn
                        {
                            Flags = body.ReadByte()
                        };
                        if (!grid[i].Has)
                            continue;
                        grid[i].Top = body.ReadInt16();
                        grid[i].Texture = body.ReadInt16();
                        grid[i].SideTexture = body.ReadInt16();
                        grid[i].Hue = body.ReadByte();
                        grid[i].SideHue = body.ReadByte();
                        grid[i].UnderSide = body.ReadInt16();
                        grid[i].UnderSideHue = body.ReadByte();
                        grid[i].Light = body.ReadUInt16();
                        if (grid[i].WaterTop)
                        {
                            grid[i].WaterDepth = body.ReadByte();
                            grid[i].SeabedTexture = body.ReadInt16();
                            grid[i].SeabedHue = body.ReadByte();
                        }
                        if (grid[i].Floats)
                            grid[i].Floor = body.ReadInt16();
                        if (!grid[i].Split)
                            continue;
                        grid[i].Bottom = body.ReadInt16();
                        grid[i].Ground = body.ReadInt16();
                        grid[i].GroundTexture = body.ReadInt16();
                        grid[i].GroundSide = body.ReadInt16();
                        grid[i].GroundHue = body.ReadByte();
                        grid[i].GroundSideHue = body.ReadByte();
                    }
                }
            }
            return true;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    public void Save(int level, int sx, int sz, long stamp, HorizonColumn[] grid)
    {
        string path = PathOf(level, sx, sz);
        string temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write(gameVersion);
                    writer.Write(level);
                    writer.Write(sx);
                    writer.Write(sz);
                    writer.Write(stamp);
                    writer.Write(grid.Length);
                }
                using (var deflate = new DeflateStream(file, CompressionLevel.Fastest, true))
                using (var body = new BinaryWriter(deflate))
                {
                    for (int i = 0; i < grid.Length; i++)
                    {
                        HorizonColumn column = grid[i];
                        body.Write(column.Flags);
                        if (!column.Has)
                            continue;
                        body.Write(column.Top);
                        body.Write(column.Texture);
                        body.Write(column.SideTexture);
                        body.Write(column.Hue);
                        body.Write(column.SideHue);
                        body.Write(column.UnderSide);
                        body.Write(column.UnderSideHue);
                        body.Write(column.Light);
                        if (column.WaterTop)
                        {
                            body.Write(column.WaterDepth);
                            body.Write(column.SeabedTexture);
                            body.Write(column.SeabedHue);
                        }
                        if (column.Floats)
                            body.Write(column.Floor);
                        if (!column.Split)
                            continue;
                        body.Write(column.Bottom);
                        body.Write(column.Ground);
                        body.Write(column.GroundTexture);
                        body.Write(column.GroundSide);
                        body.Write(column.GroundHue);
                        body.Write(column.GroundSideHue);
                    }
                }
            }
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }
        catch (System.Exception)
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (System.Exception)
            {
            }
        }
    }
}
