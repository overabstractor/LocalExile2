using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>Server objects whose client scripts reach another object through an object variable the server sets (S→C
/// 0x304 with an object value): the fallen Hooded One's <c>controller</c> and his controller's <c>mentor</c>
/// (<see cref="Poe2MentorController"/>). Sent after both objects are created, on entering and again whenever either is
/// created again (a new object has no variables).</summary>
public sealed partial class InstanceSessionPoe2
{
    // The links of object i (both directions), when it is one end of a pair whose other end is on the client.
    private IEnumerable<byte[]> ObjectLinks(int i)
    {
        if (Poe2Build.Is100) yield break;   // 0x304 in 1.0.0 is not known
        if (!Poe2MentorController.Enabled || !_objects[i].Present(_questFlags)) yield break;
        string type = _objects[i].TypePath;
        bool mentor = string.Equals(type, Poe2MentorController.Mentor, StringComparison.OrdinalIgnoreCase);
        bool controller = string.Equals(type, Poe2MentorController.Controller, StringComparison.OrdinalIgnoreCase);
        if (!mentor && !controller) yield break;
        string other = mentor ? Poe2MentorController.Controller : Poe2MentorController.Mentor;
        // The nearest of the other type (the controller is placed at its Hooded One's cell).
        int j = -1;
        long best = long.MaxValue;
        for (int k = 0; k < _objects.Length; k++)
        {
            if (!string.Equals(_objects[k].TypePath, other, StringComparison.OrdinalIgnoreCase) || !_objects[k].Present(_questFlags)) continue;
            long d = (long)(_objects[k].GridX - _objects[i].GridX) * (_objects[k].GridX - _objects[i].GridX)
                + (long)(_objects[k].GridY - _objects[i].GridY) * (_objects[k].GridY - _objects[i].GridY);
            if (d < best) (best, j) = (d, k);
        }
        if (j < 0) yield break;
        var (m, c) = mentor ? (i, j) : (j, i);
        yield return InstanceGealPoe2.SetValues(ServerObjectId(m), (Poe2MentorController.ControllerVariable, InstanceGealPoe2.Value.Object(ServerObjectId(c))));
        yield return InstanceGealPoe2.SetValues(ServerObjectId(c), (Poe2MentorController.MentorVariable, InstanceGealPoe2.Value.Object(ServerObjectId(m))));
    }

    // On entering: every pair once (from its Hooded One's side).
    private IEnumerable<byte[]> ObjectLinkMessages()
    {
        for (int i = 0; i < _objects.Length; i++)
            if (string.Equals(_objects[i].TypePath, Poe2MentorController.Mentor, StringComparison.OrdinalIgnoreCase))
                foreach (var m in ObjectLinks(i)) yield return m;
    }
}
