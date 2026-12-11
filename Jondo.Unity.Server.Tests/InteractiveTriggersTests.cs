using Jondo.Unity.Protocol.Game;
using Jondo.Unity.Server.Handlers;
using Jondo.Unity.Server.Managers;
using Jondo.Unity.World.Content;
using Xunit;

namespace Jondo.Unity.Server.Tests;

public sealed class InteractiveTriggersTests
{
    private const string Triggers = """
        {"triggers":[
          {"map":1,"element":10,"targets":[{"targetMap":2,"element":20,"state":1,"timeoutSeconds":5}]},
          {"map":3,"element":11,"targets":[{"targetMap":2,"element":20,"state":0}]},
          {"map":1,"element":12,"targets":[{"element":12,"state":1,"timeoutSeconds":7}]}
        ]}
        """;
    private const string Gates = """{"gates":[{"map":2,"element":20,"cells":[100,101]}]}""";

    [Fact]
    public void Cross_map_targets_share_state_and_old_timeouts_cannot_undo_new_actions()
    {
        var engine = new InteractiveTriggers.Engine(InteractiveTriggerContent.Parse(Triggers, Gates));
        Assert.True(engine.IsBlocked(2, 100));
        var opened = Assert.Single(engine.Apply(engine.Find(1, 10)!));
        Assert.False(engine.IsBlocked(2, 100));
        Assert.Empty(engine.Apply(engine.Find(1, 10)!));
        var closed = Assert.Single(engine.Apply(engine.Find(3, 11)!));
        Assert.Equal(0, closed.State);
        Assert.Null(engine.Expire(opened));
        Assert.True(engine.IsBlocked(2, 101));
    }

    [Fact]
    public void Movement_may_leave_a_closed_gate_but_cannot_cross_or_enter_it()
    {
        static bool Blocked(int cell) => cell == 100;
        Assert.False(WorldMoveHandler.CrossesClosedGate([100, 101], 100, Blocked));
        Assert.True(WorldMoveHandler.CrossesClosedGate([99, 100, 101], 99, Blocked));
        Assert.True(WorldMoveHandler.CrossesClosedGate([100], 99, Blocked));
    }

    [Fact]
    public void Self_target_timeout_is_its_own_action_and_reopens_after_expiry()
    {
        var engine = new InteractiveTriggers.Engine(InteractiveTriggerContent.Parse(Triggers, Gates));
        var change = Assert.Single(engine.Apply(engine.Find(1, 12)!));
        Assert.Equal(7, change.TimeoutSeconds);
        Assert.NotNull(engine.Expire(change));
        Assert.Single(engine.Apply(engine.Find(1, 12)!));
    }

    [Fact]
    public void Gate_cells_keep_original_walkability_but_legacy_obstacles_are_explicitly_freed()
    {
        var target = new InteractiveTriggerContent.Target(2, 20, [50], [100, 101]);
        var opened = InteractiveTriggers.ObstacleUpdates(target, 1, c => c == 100);
        Assert.Equal(new[] { new MapObstacle(50, MapObstacleState.ObstacleOpened),
            new MapObstacle(100, MapObstacleState.ObstacleOpened) }, opened);
    }

    [Fact]
    public void Shared_legacy_obstacles_are_resolved_across_all_actions()
    {
        const string triggers = """
            {"triggers":[
              {"map":1,"element":1,"targets":[{"targetMap":2,"element":20,"state":1}]},
              {"map":3,"element":3,"targets":[{"targetMap":2,"element":20,"state":0,"obstacles":[45]}]}
            ]}
            """;
        var engine = new InteractiveTriggers.Engine(InteractiveTriggerContent.Parse(triggers, """{"gates":[]}"""));
        Assert.True(engine.IsBlocked(2, 45));
        var change = Assert.Single(engine.Apply(engine.Find(1, 1)!));
        Assert.Equal(0, change.TimeoutSeconds);
        Assert.True(engine.IsOpenedObstacle(2, 45));
        Assert.False(engine.IsBlocked(2, 45));
    }

    [Fact]
    public void Shared_target_conflicts_and_nonbinary_gate_states_are_rejected()
    {
        const string conflicting = """
            {"triggers":[
              {"map":1,"element":1,"targets":[{"element":20,"state":1,"obstacles":[10]}]},
              {"map":1,"element":2,"targets":[{"element":20,"state":0,"obstacles":[11]}]}
            ]}
            """;
        Assert.Throws<InvalidDataException>(() => InteractiveTriggerContent.Parse(conflicting, """{"gates":[]}"""));
        Assert.Throws<InvalidDataException>(() => InteractiveTriggerContent.Parse(
            """{"triggers":[{"map":1,"element":1,"targets":[{"targetMap":2,"element":20,"state":2}]}]}""", Gates));
    }

    [Fact]
    public void Plate_gate_element_and_obstacle_collisions_are_rejected()
    {
        var definitions = InteractiveTriggerContent.Parse(Triggers, Gates);
        var plate = new PlateGates.Gate { MapId = 2, Elements = [30], Obstacles = [100], Plates = [1] };
        Assert.Throws<InvalidDataException>(() =>
            InteractiveTriggers.ValidatePlateConflicts(definitions, map => map == 2 ? plate : null));
        plate = new PlateGates.Gate { MapId = 2, Elements = [20], Obstacles = [], Plates = [1] };
        Assert.Throws<InvalidDataException>(() =>
            InteractiveTriggers.ValidatePlateConflicts(definitions, map => map == 2 ? plate : null));
    }

    [Theory]
    [InlineData("""{"gates":[{"map":2,"element":20,"cells":[560]}]}""")]
    [InlineData("""{"gates":[{"map":2,"element":20,"cells":[1]},{"map":2,"element":21,"cells":[1]}]}""")]
    public void Invalid_or_overlapping_gate_cells_are_rejected(string gates)
        => Assert.Throws<InvalidDataException>(() => InteractiveTriggerContent.Parse(Triggers, gates));
}
