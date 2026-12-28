using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Excavation;

/// A pickaxe or a weapon in the store of a town, as good and as worn as it came in.
readonly record struct StoredTool(string Record, int Level, string Material, string Company, float Charges)
{
    internal bool IsPickaxe => Record == Pickaxe.Item;
}

enum Making : byte { None, Pickaxe, Weapon }

/// The tools of a town. None appears out of nothing: a smith makes them out of its iron and takes hours for it, a caravan sells them, or a player
/// brings them. Whoever needs one fetches it here, and brings it back when they change trades. Saved with the town.
sealed class Armory
{
    internal const int Most = 60;
    const double PickaxeHours = 6, WeaponHours = 8; // of an ordinary smith, by day
    const int Spare = 1;
    const string Club = "52295-rebirth.mod", Sword = "901-gamedata.base", Bow = "66534-Newwworld.mod"; // Iron Club, Longsword, Toothpick
    static int IronFor(string piece) => piece switch { Bow => 5, Sword => 4, _ => 3 };

    readonly List<StoredTool> _tools = [];
    public Making Making;
    public double Work;
    string _piece = ""; // the weapon on the anvil

    internal int Pickaxes => _tools.Count(t => t.IsPickaxe);
    internal int Weapons => _tools.Count - Pickaxes;
    /// How far the piece on the anvil is, 0 to 1.
    internal double Done => Making == Making.None ? 0 : Math.Min(1, Work / Hours(Making));
    static double Hours(Making what) => what == Making.Pickaxe ? PickaxeHours : WeaponHours;

    public void Clear()
    {
        _tools.Clear();
        (Making, Work, _piece) = (Making.None, 0, "");
    }

    internal static bool IsWeapon(ItemInstance i) => i.Type is FcsRecordType.Weapon or FcsRecordType.Crossbow && i.Record != Pickaxe.Item;

    /// The game keeps what somebody fights with apart from what they carry: without this they strike with empty hands, or with a blade they gave back.
    internal static void Hands(PopulationData data, CharacterCold cold) => CharacterRefresh.Refresh(data, cold, CharacterRefreshKind.Equipment);

    internal bool Put(ItemInstance i)
    {
        if (_tools.Count >= Most || i.Record != Pickaxe.Item && !IsWeapon(i)) return false;
        _tools.Add(new(i.Record, i.Level, i.MaterialId, i.CompanyId, i.Charges));
        return true;
    }

    /// What a town that has long been there has put by.
    internal void Stock(int pickaxes)
    {
        for (; pickaxes > 0; pickaxes--) _tools.Add(new(Pickaxe.Item, 0, "", "", Pickaxe.Durability));
    }

    /// A crossbow for who shoots better than they strike, a blade for who has learned to use one, and else a club.
    static string Suits(Townsman one) => one.Of(Vocation.Archer) > one.Of(Vocation.Warrior) ? Bow : one.Of(Vocation.Warrior) >= 25 ? Sword : Club;

    /// The best one there is goes out: the least worn pickaxe, the finest weapon of the kind they are good with.
    internal ItemInstance? Take(PopulationData data, bool pickaxe, bool shoots = false)
    {
        int Worth(StoredTool t) => t.Level + (data.Db.Find(t.Record)?.Type == FcsRecordType.Crossbow == shoots ? 1000 : 0);
        int best = -1;
        for (int i = 0; i < _tools.Count; i++)
            if (_tools[i].IsPickaxe == pickaxe && (best < 0 || (pickaxe ? _tools[i].Charges > _tools[best].Charges : Worth(_tools[i]) > Worth(_tools[best])))) best = i;
        if (best < 0) return null;
        var tool = _tools[best];
        _tools.RemoveAt(best);
        if (data.Items.Create(tool.Record, 1) is not { } item) return null; // of a mod that is gone
        (item.Level, item.Charges) = (tool.Level, tool.Charges);
        if (tool.Material.Length > 0) item.MaterialId = tool.Material;
        if (tool.Company.Length > 0) item.CompanyId = tool.Company;
        return item;
    }

    /// Bolts for the crossbow of a guard who shot the last: a smith makes a bundle out of a plate of iron.
    internal static void Bolts(Cave cave, PopulationData data, Meitou.Simulation.Items.Inventory bag, ItemInstance bow)
    {
        if (data.Db.Find(bow.Record)?.GetReferences("ammo") is not [{ TargetStringId: var bolts }, ..] || bag.All().Any(i => i.Record == bolts)
            || Townsfolk.Hands(cave, Job.Smith) <= 0 || TownEconomy.Has(cave, Good.Iron) < 1 || data.Items.Create(bolts, 1) is not { } bundle || !bag.Add(bundle)) return;
        TownEconomy.Add(cave, Good.Iron, -1);
    }

    internal void Lose(double share)
    {
        for (int n = (int)Math.Ceiling(share * _tools.Count); n > 0; n--) _tools.RemoveAt(_tools.Count - 1);
    }

    /// How many are still to be made, for those who have none and a spare one.
    static (int Pickaxes, int Weapons) Wanted(Cave cave)
    {
        var town = cave.Growth;
        if (cave.Colony is null) return (town.Lacking + Spare - town.Armory.Pickaxes, 0); // their guards are armed by their own faction
        int Of(Job job) => town.Folk.Values.Count(o => o.Job == job && o.Grown >= 1);
        int diggers = Of(Job.Digger);
        return (diggers == 0 ? 0 : Math.Max(0, diggers - town.Hands) + Spare - town.Armory.Pickaxes, Of(Job.Guard) - town.Defence.Arms.Count - town.Armory.Weapons);
    }

    /// An hour at the anvil.
    internal static void Hour(Cave cave, double hour)
    {
        if (hour % 24 is < 7 or >= 19 /* the night of a skeleton is in what its work is worth */ || cave.Growth.Hungry > 0) return;
        var a = cave.Growth.Armory;
        double smiths = Townsfolk.Hands(cave, Job.Smith);
        if (smiths <= 0) return;
        if (a.Making == Making.None)
        {
            var (pickaxes, weapons) = Wanted(cave);
            // Weapons first when somebody is on the way, else in turns.
            var next = weapons > 0 && (pickaxes <= 0 || cave.Growth.Defence.Coming is { Told: true } || a.Pickaxes > a.Weapons) ? Making.Weapon : pickaxes > 0 ? Making.Pickaxe : Making.None;
            string piece = next != Making.Weapon ? "" : cave.Growth.Folk.Where(f => f.Value is { Job: Job.Guard, Grown: >= 1 } && !cave.Growth.Defence.Arms.Contains(f.Key)).Select(f => Suits(f.Value)).Skip(a.Weapons).FirstOrDefault(Club);
            if (next == Making.None || a._tools.Count >= Most || !TownEconomy.Forge(cave, next == Making.Pickaxe ? TownEconomy.PickaxeIron : IronFor(piece))) return;
            (a.Making, a.Work, a._piece) = (next, 0, piece);
        }
        a.Work += smiths * (cave.Growth.Rooms(RoomUse.Workshop) > 0 ? 1.5 : 1);
        if (a.Work < Hours(a.Making)) return;
        int skill = (int)cave.Growth.Folk.Values.Where(o => o.Job == Job.Smith).Select(o => o.Of(Vocation.Artisan)).DefaultIfEmpty(20).Max();
        a._tools.Add(a.Making == Making.Pickaxe ? new(Pickaxe.Item, 0, "", "", Pickaxe.Durability) : new(a._piece, Math.Clamp(skill, 5, 60), "", "", 1));
        (a.Making, a.Work, a._piece) = (Making.None, 0, "");
    }

    /// A town without a smith buys one from the caravan, for twice the iron.
    internal static void Buy(Cave cave)
    {
        if (Townsfolk.Hands(cave, Job.Smith) > 0) return;
        var a = cave.Growth.Armory;
        var (pickaxes, weapons) = Wanted(cave);
        for (int n = Math.Min(2, pickaxes); n > 0 && Pay(2 * TownEconomy.PickaxeIron); n--) a.Stock(1);
        for (int n = Math.Min(2, weapons); n > 0 && Pay(2 * IronFor(Club)); n--) a._tools.Add(new(Club, 10, "", "", 1));

        bool Pay(double iron)
        {
            if (TownEconomy.Has(cave, Good.Iron) < iron) return false;
            TownEconomy.Add(cave, Good.Iron, -iron);
            return true;
        }
    }

    public void Write(BinaryWriter w)
    {
        w.Write((byte)Making); w.Write(Work); w.Write(_piece); w.Write((byte)_tools.Count);
        foreach (var t in _tools) { w.Write(t.Record); w.Write(t.Level); w.Write(t.Material); w.Write(t.Company); w.Write(t.Charges); }
    }

    public void Read(BinaryReader r)
    {
        Clear();
        (Making, Work) = (r.ReadByte() is <= (byte)Making.Weapon and var m ? (Making)m : throw new InvalidDataException("Unknown work of a smith"), r.ReadDouble());
        _piece = r.ReadString();
        for (int n = r.ReadByte(); n > 0; n--) _tools.Add(new(r.ReadString(), r.ReadInt32(), r.ReadString(), r.ReadString(), r.ReadSingle()));
    }

    public void Hash(ref StateHasher h)
    {
        h.Add((int)Making); h.Add(Work); h.Add(_tools.Count);
        foreach (var t in _tools) { h.Add(Rng.StableHash(t.Record)); h.Add(t.Level); h.Add(t.Charges); }
    }
}
