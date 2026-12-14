using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The server's calls of client Functions (S→C 0x2ba, <see cref="InstanceGealPoe2"/>; the Functions,
/// <see cref="Poe2ClientFunctions"/>). Their triggers are the server's scripts, which are not shipped, so nothing calls
/// them on its own yet; the chat command <c>/geal &lt;Function&gt;</c> (a test aid) calls one on the nearest object of
/// the area that has it: the rolled variables first (S→C 0x304), then the call, with the player as <c>arg1</c> where the
/// Function takes it.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>The messages that call <paramref name="function"/> on the object <paramref name="objectId"/>: its rolled
    /// variables (S→C 0x304), then the call (S→C 0x2ba).</summary>
    public IEnumerable<byte[]> CallClientFunction(uint objectId, Poe2ClientFunctions.Function function)
    {
        if (function.Rolled.Count > 0 && !Poe2Build.Is100)   // 0x304 in 1.0.0 is not known
            yield return InstanceGealPoe2.SetVariables(objectId,
                [.. function.Rolled.Select(r => (r.Variable, _random.Next(r.Min, r.Max + 1)))]);
        yield return function.Arg == Poe2ClientFunctions.Argument.Player
            ? InstanceGealPoe2.CallFunction(objectId, function.Name, InstanceGealPoe2.Value.Object(PlayerId))
            : InstanceGealPoe2.CallFunction(objectId, function.Name);
    }

    private IReadOnlyList<byte[]>? HandleGeal(ReadOnlySpan<byte> message, double now)
    {
        if (InstanceShopPoe2.ReadChat(message) is not { } text) return null;
        string t = text.Trim();
        if (!t.StartsWith("/geal", StringComparison.OrdinalIgnoreCase) || (t.Length > 5 && !char.IsWhiteSpace(t[5]))) return null;
        string name = t[5..].Trim();
        if (name.Length == 0)
            return [InstanceShopPoe2.ChatLine("/geal <Function>: calls a client Function on the nearest object that has it (" +
                string.Join(", ", Poe2ClientFunctions.All.Select(f => f.Name).Distinct()) + ")")];
        lock (_lock)
        {
            var (px, py) = Walk.Cell(now);
            (uint Id, Poe2ClientFunctions.Function F, long D)? best = null;
            void Consider(uint id, string owner, int x, int y)
            {
                if (Poe2ClientFunctions.Of(owner, name) is not { } f) return;
                long d = (long)(x - px) * (x - px) + (long)(y - py) * (y - py);
                if (best is null || d < best.Value.D) best = (id, f, d);
            }
            for (int i = 0; i < _monsters.Count; i++)
            {
                if (_dormant.Length > i && _dormant[i] || _monsterLife[i] <= 0) continue;
                var (x, y) = MonsterCell(i, now);
                Consider(MonsterId(i), _monsters[i].VarietyId, x, y);
            }
            for (int i = 0; i < _objects.Length; i++)
                if (_objects[i].Present(_questFlags)) Consider(ServerObjectId(i), _objects[i].TypePath, _objects[i].GridX, _objects[i].GridY);
            if (best is not { } target) return [InstanceShopPoe2.ChatLine($"/geal: no object of this area has a server-called Function {name}")];
            return [.. CallClientFunction(target.Id, target.F),
                InstanceShopPoe2.ChatLine($"/geal: {target.F.Owner.Split('/')[^1]}.{name} on object {target.Id}")];
        }
    }
}
