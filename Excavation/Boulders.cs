using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

/// Rocks people can place in what they dig, so that it looks like a natural cave. They are buildings of the game's own menu, made of the stone that digging leaves.
/// The game gives a building one texture everywhere: here each rock is drawn again over it with the stone of where it stands.
static class Boulders
{
    const string Group = "Cave Rock", Prefix = "rock-";
    const string DefaultStart = "5359-gamedata.base"; // the research every game begins with
    const string Stone = "2339-Newwworld.mod"; // the game's material for the caves of the mesas

    /// Id: kept in saves, never to be changed.
    readonly record struct Kind(string Id, string Name, string Model, float Scale, int Cost);

    /// Of the game's rocks, only some have a body as large as they look: people walk through the others.
    static readonly Kind[] Kinds =
    [
        new("excavation-rock-small", "Cave Rock: Small", "SmoothBoulder02", 0.45f, 1),
        new("excavation-rock-round", "Cave Rock: Round", "SmoothBoulder06", 0.8f, 2),
        new("excavation-rock-standing", "Cave Rock: Standing", "Rock_Yardang04", 0.25f, 2),
        new("excavation-rock-broad", "Cave Rock: Broad", "SmoothBoulder05", 1.3f, 3),
        new("excavation-rock-large", "Cave Rock: Large", "SmoothBoulder04", 1.7f, 5),
    ];

    static string Model(Kind k) => $"newland/Assets/Rocks/{k.Model}.mesh";

    /// Names may be in each player's language: the game leaves them out when it compares the data of two players.
    public static void Add(ModDataContext data)
    {
        if (data.Data.Find(DefaultStart) is null || data.Data.Find(DigWork.RawStone) is null || data.Data.Find(Stone) is null) return;
        Hooks.Run("names in the player's language", () => Words.Use(Meitou.Localisation.Loc.Language.Code)); // this comes before the rest of the mod starts
        var known = new List<FcsReference>();
        foreach (var k in Kinds)
        {
            var part = data.Add(k.Id + "-part", FcsRecordType.BuildingPart, k.Name);
            part.Filenames["phs or mesh"] = $@".\data\{Model(k).Replace('/', '\\')}";
            part.Filenames["xml collision"] = $@".\data\newland\Assets\Rocks\{k.Model}_COL.xml";
            (part.Bools["above ground"], part.Bools["affects footprint"]) = (true, true);
            (part.Ints["material match chance"], part.Ints["rotation axis"], part.Floats["density"]) = (100, 1, 1);
            part.References["material"] = [new FcsReference(Stone, 0, 0, 0)];

            var rock = data.Add(k.Id, FcsRecordType.Building, Words.Of(k.Name));
            rock.Bools["is interior furniture"] = true;
            (rock.Ints["build materials"], rock.Ints["max operators"], rock.Ints["exterior material"], rock.Ints["itemtype limit"]) = (k.Cost, -1, 8, 4);
            (rock.Floats["build speed mult"], rock.Floats["building height"], rock.Floats["hardness"], rock.Floats["max slope"]) = (1, 6, 30, 35);
            (rock.Floats["scale"], rock.Floats["vertical position tolerance"], rock.Floats["interior integrity"]) = (k.Scale, 20, 100);
            (rock.Strings["building category"], rock.Strings["building group"]) = ("INTERIOR", Words.Of(Group));
            rock.Strings["Description"] = Words.Of("Makes a place you dug look like a natural cave. It takes the color of the stone around it.");
            rock.References["parts"] = [new FcsReference(k.Id + "-part", 0, 100, 0)];
            rock.References["construction"] = [new FcsReference(DigWork.RawStone, k.Cost, 0, 0)];
            known.Add(new(k.Id, 0, 0, 0));
        }
        data.Edit(DefaultStart).References["enable buildings"] = known;
    }

    public static void Install(ModContext c)
    {
        (int World, long Revision, object? Buildings) drawn = (-1, -1, null);
        (string Key, ModMesh[] Meshes, Vector3? Tint)[] rocks = [];
        var files = new Dictionary<(string, string), string>();
        c.AddFrame(frame =>
        {
            if (frame.TitleOpen) return;
            var snapshot = frame.Snapshot;
            // The number alone may be the same after a load, and it is not told apart for who plays in another's game.
            var now = (frame.WorldNumber, snapshot.BuildingsRevision, (object?)snapshot.Buildings);
            if (drawn != now)
            {
                if (Halls.Install?.DataDirectory is not { } folder) return;
                rocks = [.. snapshot.Buildings.Where(b => b is { Complete: true, Destroyed: false }).Select(b => (Site: b, Kind: Array.Find(Kinds, k => k.Id == b.Record))).Where(p => p.Kind.Id is not null)
                    .Select(p => (Prefix + p.Site.Id, new[] { new ModMesh(FileOf(folder, p.Kind, CaveView.StoneAt(p.Site.Position)), Place(p.Site)) }, CaveView.StoneTint(p.Site.Position)))];
                drawn = now;
            }
            foreach (var (key, meshes, tint) in rocks) c.Meshes.Draw(key, meshes, tint);
        });

        string FileOf(string folder, Kind k, string stone)
        {
            if (files.TryGetValue((k.Id, stone), out var file)) return file;
            Directory.CreateDirectory(CaveView.Folder);
            file = Path.Combine(CaveView.Folder, $"{k.Id}-{files.Count}.mesh");
            var mesh = Rough(Mesh.Load(Path.Combine(folder, Model(k))), k.Scale);
            // Darker at the foot and below, as the walls are: what comes in from the mouth does not light a rock from everywhere.
            mesh.Save(file, stone, (p, n) => new(new Vector3((0.34f + 0.2f * (n.Y + 1)) * (0.6f + 0.4f * Mood.Step(-2, 14, p.Y))), 1));
            return files[(k.Id, stone)] = file;
        }
    }

    /// These models are smooth and have no texture of their own: the rock gets edges and hollows, always outside of the model under it, and the stone is laid on from the sides.
    static Mesh Rough(Mesh model, float scale)
    {
        const float texture = 48, facet = 5;
        var mesh = new Mesh();
        foreach (var (a, b, c) in model.Triangles) Split(a * scale, b * scale, c * scale, 0);
        return mesh;

        void Split(Vector3 a, Vector3 b, Vector3 c, int depth)
        {
            float ab = Vector3.Distance(a, b), bc = Vector3.Distance(b, c), ca = Vector3.Distance(c, a), longest = MathF.Max(ab, MathF.Max(bc, ca));
            if (depth < 12 && longest > facet)
            {
                // The longest side is halved, the same way in both triangles that share it: no gaps open between them.
                if (ab == longest) { var m = (a + b) / 2; Split(a, m, c, depth + 1); Split(m, b, c, depth + 1); }
                else if (bc == longest) { var m = (b + c) / 2; Split(a, b, m, depth + 1); Split(a, m, c, depth + 1); }
                else { var m = (c + a) / 2; Split(a, b, m, depth + 1); Split(m, b, c, depth + 1); }
                return;
            }
            (a, b, c) = (Out(a), Out(b), Out(c));
            var n = Vector3.Cross(b - a, c - a);
            if (n.LengthSquared() < 1e-6f) return;
            n = Vector3.Normalize(n);
            if (Vector3.Dot(n, a + b + c) < 0) n = -n;
            var side = Vector3.Abs(n);
            var along = side.X >= side.Y && side.X >= side.Z ? Vector3.UnitZ : Vector3.UnitX;
            var up = side.Y > side.X && side.Y > side.Z ? Vector3.UnitZ : Vector3.UnitY;
            mesh.Triangle(At(a), At(b), At(c));

            Mesh.Vertex At(Vector3 p) => new(p, Vector3.Normalize(n + Vector3.Normalize(p) * 0.6f), along, new Vector2(Vector3.Dot(p, along), Vector3.Dot(p, up)) / texture);
        }

        static Vector3 Out(Vector3 p)
        {
            float ledge = MathF.Floor(Mood.Noise(p / 11) * 4) / 4;
            return p * (1.02f + 0.13f * ledge + 0.06f * Mood.Noise(p / 4));
        }
    }

    static Matrix4x4 Place(BuildingSnapshot b) => Matrix4x4.CreateFromQuaternion(b.Rotation) * Matrix4x4.CreateTranslation(b.Position);
}
