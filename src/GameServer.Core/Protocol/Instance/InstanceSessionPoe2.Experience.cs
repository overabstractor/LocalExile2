using GameServer.Core.Accounts;
using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

// Experience from kills and the level it reaches (PORTING-POE2.md, wave 24).
public sealed partial class InstanceSessionPoe2
{
    private IReadOnlyList<uint> _levelStarts = [];
    private Action<int>? _onLevel;
    private Action<uint, uint>? _onProgress;
    private uint _experience;
    private int _level;
    private int _maximumLife, _maximumEnergyShield;
    private int _maximumMana;

    /// <summary>The player's total experience (the server's).</summary>
    public uint Experience { get { lock (_lock) return _experience; } }

    /// <summary>The player's level from <see cref="Experience"/> (1 without the experience table).</summary>
    public int Level { get { lock (_lock) return _level; } }

    private void InitExperience(IReadOnlyList<uint>? levelStarts, Action<int>? onLevel)
    {
        (_levelStarts, _onLevel, _experience) = (levelStarts ?? [], onLevel, _player.Experience);
        _level = Progression.LevelFor(_experience, _levelStarts);
        (_maximumLife, _maximumMana, _maximumEnergyShield) = ((int)_player.Life, (int)_player.Mana, (int)_player.EnergyShield);
    }

    // The experience and the gold go to the save together whenever either moves (wave 29).
    private void ProgressChanged() => _onProgress?.Invoke(_experience, _gold);

    /// <summary>PoE2's own progression rules (wave 107, <see cref="Poe2ProgressionRules"/>): the endgame death penalty
    /// and the level 95+ penalty. Off unless Game_POE2_PROGRESSION_RULES=1.</summary>
    public bool ProgressionRules { get; set; } = Poe2ProgressionRules.Enabled;

    // The death's experience penalty (wave 107): in the endgame, 10 % of the level's experience, never below its start;
    // the client is sent the new total (0x2f9) and the save follows. Called once per death, at its first tick.
    private IEnumerable<byte[]> DeathExperiencePenalty()
    {
        if (!ProgressionRules || !Poe2ProgressionRules.DeathPenaltyApplies(_area)) yield break;
        uint loss = Poe2ProgressionRules.DeathExperienceLoss(_experience, _levelStarts);
        if (loss == 0) yield break;
        _experience -= loss;
        yield return InstanceProgressionPoe2.PlayerExperience(PlayerId, _experience);
        ProgressChanged();
    }

    // A kill's experience, as PoE1's server: DefaultMonsterStats' Experience at the monster's level × the variety's
    // ExperienceMultiplier, with the level penalty (S→C 0x2f9 on the player). A new level refills life and mana at the
    // class's new maximums.
    private IEnumerable<byte[]> GainExperience(int monster)
    {
        var m = _monsters[monster];
        if (m.LevelStats is not { } stats || _playerLife <= 0) yield break;
        uint gain = Progression.MonsterExperience(stats.Experience, m.Variety?.ExperienceMultiplier ?? 100,
            MonsterRarity.Normal, _level, m.Level);
        if (ProgressionRules) gain = Poe2ProgressionRules.WithHighLevelFactor(gain, _level);   // wave 107
        uint after = Progression.AddExperience(_experience, gain, _levelStarts);
        if (after == _experience) yield break;
        _experience = after;
        yield return InstanceProgressionPoe2.PlayerExperience(PlayerId, _experience);
        int level = Progression.LevelFor(_experience, _levelStarts);
        if (level <= _level) { ProgressChanged(); yield break; }
        foreach (var m2 in ReachLevel(level)) yield return m2;
    }

    // The player at a new level: full pools at the class's new maximums, the stats, the passive points.
    private IEnumerable<byte[]> ReachLevel(int level)
    {
        _level = level;
        var sheet = CurrentSheet();
        (_maximumLife, _maximumMana, _playerLife, _playerMana) = (sheet.MaximumLife, sheet.MaximumMana, sheet.MaximumLife, sheet.MaximumMana);
        (_maximumEnergyShield, _playerEnergyShield) = (sheet.MaximumEnergyShield, sheet.MaximumEnergyShield);
        foreach (var statsMessage in InstanceCombatPoe2.PlayerStatsUpdate(PlayerId, sheet.Stats)) yield return statsMessage;
        yield return InstanceCombatPoe2.LifeUpdate(PlayerId, _maximumLife);
        if (_maximumEnergyShield > 0) yield return InstanceCombatPoe2.LifeUpdate(PlayerId, _playerEnergyShield, InstanceCombatPoe2.EnergyShieldPool);
        yield return InstanceCombatPoe2.LifeUpdate(PlayerId, _maximumMana, InstanceCombatPoe2.ManaPool);
        yield return PassivesMessage();
        _onLevel?.Invoke(level);
        ProgressChanged();
    }
}
