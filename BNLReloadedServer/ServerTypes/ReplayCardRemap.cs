using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Servers;

namespace BNLReloadedServer.ServerTypes;

// Recordings keep the card keys of the catalogue they were played with. When a card is later deleted, the client
// cannot resolve it: a unit carrying a deleted gear is never created (an invisible hero), a unit update naming a
// deleted effect is discarded whole, and a kill by a deleted gear drops out of the kill feed. Before replay packets
// reach the viewer, a deleted gear becomes the hero's default gear in the same loadout slot (perks replace gear in
// place) and deleted effects are left out. Packets that need no change are sent byte for byte.
public sealed class ReplayCardRemap
{
    private const byte ZoneService = 6, UnitCreate = 10, UnitUpdateId = 11, Kill = 67;

    private readonly Func<Key, Card?> _card;
    private readonly Dictionary<Key, Key> _gears = [];
    private readonly Dictionary<Key, bool> _exists = [];

    public int RewrittenPackets { get; private set; }

    public ReplayCardRemap(Func<Key, Card?>? card = null) => _card = card ?? (key => key.GetCard<Card>());

    private bool Exists(Key key)
    {
        if (!_exists.TryGetValue(key, out var exists)) _exists[key] = exists = _card(key) != null;
        return exists;
    }

    private Key MapGear(Key key) => _gears.GetValueOrDefault(key, key);

    public byte[] Rewrite(byte[] frames)
    {
        lock (_exists) return RewriteFrames(frames);
    }

    private byte[] RewriteFrames(byte[] frames)
    {
        List<(int Start, int End, byte[]? Replacement)>? changes = null;
        int offset = 0;
        while (offset < frames.Length)
        {
            int start = offset, length = 0, shift = 0;
            byte b;
            do
            {
                if (offset >= frames.Length || shift > 28) return Apply(frames, changes);
                b = frames[offset++];
                length |= (b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            if (length < 0 || offset + length > frames.Length) return Apply(frames, changes);
            if (length >= 2 && frames[offset] == ZoneService &&
                frames[offset + 1] is UnitCreate or UnitUpdateId or Kill)
            {
                byte[]? packet = null;
                try { packet = Packet(frames, offset, length); }
                catch (Exception e) when (e is IOException or ArgumentException or OverflowException or
                                              IndexOutOfRangeException or InvalidDataException) { }
                if (packet != null) (changes ??= []).Add((start, offset + length, packet));
            }
            offset += length;
        }
        return Apply(frames, changes);
    }

    private static byte[] Apply(byte[] frames, List<(int Start, int End, byte[]? Replacement)>? changes)
    {
        if (changes == null) return frames;
        using var output = new MemoryStream(frames.Length + 64);
        int copied = 0;
        foreach (var (start, end, replacement) in changes)
        {
            output.Write(frames, copied, start - copied);
            output.Write(replacement!);
            copied = end;
        }
        output.Write(frames, copied, frames.Length - copied);
        return output.ToArray();
    }

    // Returns the re-framed packet, or null when it is unchanged.
    private byte[]? Packet(byte[] frames, int offset, int length)
    {
        var message = frames[offset + 1];
        using var input = new BinaryReader(new MemoryStream(frames, offset + 2, length - 2, false));
        var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(ZoneService);
        writer.Write(message);
        if (message == UnitCreate)
        {
            var id = input.ReadUInt32();
            var unit = UnitInit.ReadRecord(input);
            if (!FixGears(unit)) return null;
            writer.Write(id);
            UnitInit.WriteRecord(writer, unit);
        }
        else if (message == UnitUpdateId)
        {
            var id = input.ReadUInt32();
            var update = UnitUpdate.ReadRecord(input);
            if (!FixUpdate(update)) return null;
            writer.Write(id);
            UnitUpdate.WriteRecord(writer, update);
        }
        else
        {
            var kill = KillInfo.ReadRecord(input);
            var source = MapGear(kill.DamageSource);
            if (source == kill.DamageSource) return null;
            kill.DamageSource = source;
            KillInfo.WriteRecord(writer, kill);
        }
        // Keep any trailing fields this server version does not know.
        var rest = input.BaseStream.Length - input.BaseStream.Position;
        if (rest > 0) writer.Write(input.ReadBytes((int)rest));
        writer.Flush();
        RewrittenPackets++;
        return RecordingSender.Frame(writer);
    }

    private bool FixGears(UnitInit unit)
    {
        if (unit.Gears is not { Count: > 0 } gears) return false;
        List<Key>? defaults = null;
        bool changed = false;
        for (int i = 0; i < gears.Count; i++)
        {
            var gear = gears[i];
            if (Exists(gear)) continue;
            if (!_gears.TryGetValue(gear, out var replacement))
            {
                defaults ??= (_card(unit.Key) as CardUnit)?.Data is UnitDataPlayer { Gears: { } heroGears } ? heroGears : [];
                if (i >= defaults.Count || !Exists(defaults[i]) || gears.Contains(defaults[i])) continue;
                _gears[gear] = replacement = defaults[i];
            }
            gears[i] = replacement;
            changed = true;
        }
        return changed;
    }

    private bool FixUpdate(UnitUpdate update)
    {
        bool changed = false;
        if (update.Effects is { Count: > 0 } effects && effects.Keys.Any(key => !Exists(key)))
        {
            update.Effects = effects.Where(e => Exists(e.Key)).ToDictionary(e => e.Key, e => e.Value);
            changed = true;
        }
        if (update.CurrentGear is { } current && MapGear(current) != current)
        {
            update.CurrentGear = MapGear(current);
            changed = true;
        }
        if (update.Ammo is { Count: > 0 } ammo && ammo.Keys.Any(key => MapGear(key) != key))
        {
            update.Ammo = ammo.ToDictionary(a => MapGear(a.Key), a => a.Value);
            changed = true;
        }
        return changed;
    }
}
