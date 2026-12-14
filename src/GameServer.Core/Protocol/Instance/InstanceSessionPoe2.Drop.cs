namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The held item leaves the cursor (PORTING-POE2.md, wave 108): dropped onto the ground with a click outside the panels
/// (C→S 0x2b), or destroyed with the town popup's Destroy or a typed /destroy (C→S 0x17, command 9). Both are PoE1's
/// 0x29 and DestroyCursorItem with the route byte; <see cref="Poe2ClientMessages.DropHeldId"/> has the client's rules.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    // The drop's and the destroy's answers, or null for any other message.
    private IReadOnlyList<byte[]>? HandleDrop(ReadOnlySpan<byte> message, double now)
    {
        if (Poe2ClientMessages.IsDropHeld(message)) return InWorld ? DropHeld(now) : [];
        if (Poe2ClientMessages.ReadCommand(message) is { Command: Poe2ClientMessages.DestroyCursorItemCommand })
            return InWorld ? DestroyHeld() : [];
        return null;
    }

    // C→S 0x2b: the held item leaves the cursor (0xde) and lies at the player's cell as a WorldItem (0x2f7), picked up
    // again as any drop (BeginPickup). The client sends it outside towns only (0x140171a00); one sent in a town is
    // refused, as the client offers Destroy there instead. Nothing held: nothing (the client sent it again on each click).
    private IReadOnlyList<byte[]> DropHeld(double now)
    {
        if (_area is { Town: true }) return [];
        if (_cursor.Items.FirstOrDefault() is not { } held || _cursor.Remove(held.Id) is not { } gone) return [];
        var at = Walk.Cell(now);
        var ground = new WorldItemObjectPoe2(at.X, at.Y, held.Item);
        uint id = _nextItemId++;
        _groundItems[id] = ground;
        _droppedByPlayer.Add(id);
        ItemsChanged();
        return [gone, InstanceProtocolPoe2.CreateObject(id, InstanceEntities.ObjectTypeHash(WorldItemObjectPoe2.MetadataPath), ground.Blob())];
    }

    // C→S 0x17 /destroy: the held item is gone (0xde). The client's popup never offers it for a quest item (0x1401720e4:
    // a red "QuestItem" line instead); a typed /destroy of one is refused here too, so that a quest is not lost.
    private IReadOnlyList<byte[]> DestroyHeld()
    {
        if (_cursor.Items.FirstOrDefault() is not { } held) return [];
        if (_itemTypesByHash.GetValueOrDefault(held.Item.TypeHash) is { } type && _quests.QuestItemOf(type.Id) is not null) return [];
        if (_cursor.Remove(held.Id) is not { } gone) return [];
        ItemsChanged();
        return [gone];
    }
}
