using System.Text.Json;
using System.Net.Sockets;
using Jondo.Unity.Launcher;
using Jondo.Unity.Protocol.Game;
using Jondo.Unity.Server.Network;
using Jondo.Unity.World.Content;
using static Jondo.Unity.World.Content.InteractiveTriggerContent;

namespace Jondo.Unity.Server.Managers;

/// <summary>Shared states of authored, optionally cross-map lever targets.</summary>
internal static class InteractiveTriggers
{
    internal const int Skill = 179;
    private static readonly object Sync = new();
    private static readonly SemaphoreSlim Changes = new(1, 1);
    private static Engine? _engine;

    internal readonly record struct Change(Target Target, int State, long Version, int TimeoutSeconds);

    internal sealed class Engine
    {
        private readonly Dictionary<(long, int), Trigger> _triggers;
        private readonly Dictionary<(long, int), Target> _cells = new();
        private readonly Dictionary<(long, int), (int State, long Version)> _states = new();
        private long _version;
        internal Definitions Definitions { get; }

        internal Engine(Definitions definitions)
        {
            Definitions = definitions;
            _triggers = definitions.Triggers.ToDictionary(t => (t.Map, t.Element));
            foreach (var target in definitions.Targets)
                foreach (int cell in target.Cells.Concat(target.Obstacles).Distinct())
                    _cells.Add((target.Map, cell), target);
        }

        internal Trigger? Find(long map, int element) => _triggers.GetValueOrDefault((map, element));
        internal int State(Target target) => _states.GetValueOrDefault((target.Map, target.Element)).State;
        internal bool IsBlocked(long map, int cell)
            => _cells.TryGetValue((map, cell), out var target) && State(target) != 1;
        internal bool IsOpenedObstacle(long map, int cell)
            => _cells.TryGetValue((map, cell), out var target) && target.Obstacles.Contains(cell) && State(target) == 1;

        internal Change[] Apply(Trigger trigger)
        {
            var changes = new List<Change>();
            foreach (var action in trigger.Targets)
            {
                if (State(action.Target) == action.State) continue;
                long version = ++_version;
                _states[(action.Target.Map, action.Target.Element)] = (action.State, version);
                changes.Add(new(action.Target, action.State, version, action.State == 0 ? 0 : action.TimeoutSeconds));
            }
            return changes.ToArray();
        }

        internal Change? Expire(Change change)
        {
            var key = (change.Target.Map, change.Target.Element);
            if (!_states.TryGetValue(key, out var current) || current.Version != change.Version) return null;
            long version = ++_version;
            _states[key] = (0, version);
            return new(change.Target, 0, version, 0);
        }
    }

    private static Engine Current()
    {
        lock (Sync)
        {
            if (_engine != null) return _engine;
            try
            {
                string triggerPath = Paths.ContentFile(TriggersFile), gatePath = Paths.ContentFile(GatesFile);
                var definitions = Parse(File.Exists(triggerPath) ? File.ReadAllText(triggerPath) : """{"triggers":[]}""",
                                        File.Exists(gatePath) ? File.ReadAllText(gatePath) : """{"gates":[]}""");
                ValidatePlateConflicts(definitions, PlateGates.On);
                return _engine = new Engine(definitions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                                       or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
            {
                throw new InvalidDataException($"[InteractiveTriggers] Cannot load authored content: {ex.Message}", ex);
            }
        }
    }

    internal static void ValidatePlateConflicts(Definitions definitions, Func<long, PlateGates.Gate?> plateOn)
    {
        foreach (var target in definitions.Targets)
        {
            var plate = plateOn(target.Map);
            if (plate != null && ConflictsWithPlate(target, plate.MapId, plate.Lever,
                plate.Elements, plate.Obstacles, plate.Plates))
                throw new InvalidDataException($"Target {target.Map}:{target.Element} conflicts with a plate gate.");
        }
    }

    internal static void Forget() { lock (Sync) _engine = null; }
    internal static Trigger[] TriggersOn(long map)
    {
        lock (Sync) return Current().Definitions.Triggers.Where(t => t.Map == map).ToArray();
    }
    internal static (Target Target, int State)[] TargetsOn(long map)
    {
        lock (Sync)
        {
            var engine = Current();
            return engine.Definitions.Targets.Where(t => t.Map == map).Select(t => (t, engine.State(t))).ToArray();
        }
    }
    internal static bool IsBlocked(long map, int cell) { lock (Sync) return Current().IsBlocked(map, cell); }
    internal static bool IsOpenedObstacle(long map, int cell) { lock (Sync) return Current().IsOpenedObstacle(map, cell); }

    internal static async Task<bool> ActivateAsync(long map, int element)
    {
        await Changes.WaitAsync();
        try
        {
            Engine engine;
            Change[] changes;
            lock (Sync)
            {
                engine = Current();
                var trigger = engine.Find(map, element);
                if (trigger == null) return false;
                changes = engine.Apply(trigger);
            }
            foreach (var change in changes)
            {
                if (change.TimeoutSeconds > 0) _ = ExpireLaterAsync(engine, change);
                lock (Sync) if (!ReferenceEquals(_engine, engine)) return true;
                await PublishAsync(change);
            }
            return true;
        }
        finally { Changes.Release(); }
    }

    private static async Task ExpireLaterAsync(Engine engine, Change change)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(change.TimeoutSeconds));
            await Changes.WaitAsync();
            try
            {
                Change? expired;
                lock (Sync) expired = ReferenceEquals(_engine, engine) ? engine.Expire(change) : null;
                if (expired.HasValue) await PublishAsync(expired.Value);
            }
            finally { Changes.Release(); }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SocketException or OperationCanceledException)
        {
            Console.WriteLine($"[InteractiveTriggers] Timeout failed: {ex.Message}");
        }
    }

    internal static MapObstacle[] ObstacleUpdates(Target target, int state, Func<int, bool> originallyWalkable)
    {
        var obstacleState = state == 1 ? MapObstacleState.ObstacleOpened : MapObstacleState.ObstacleClosed;
        return target.Obstacles.Concat(target.Cells.Where(originallyWalkable)).Distinct()
            .Select(cell => new MapObstacle(cell, obstacleState)).ToArray();
    }

    internal static MapObstacle[] ObstacleUpdates(Target target, int state)
        => ObstacleUpdates(target, state, cell => MapManager.WalkableCells.TryGetValue(target.Map, out var walkable)
                                                  && walkable.Contains(cell));

    private static async Task PublishAsync(Change change)
    {
        var target = change.Target;
        var element = Interactives.ByElementId(target.Map, target.Element);
        if (element.Id != 0)
            await SessionRegistry.BroadcastToMapAsync(target.Map,
                new StatedElementUpdatedEvent(new(element.Id, element.Cell, change.State, false)));
        else
            Console.WriteLine($"[InteractiveTriggers] Target element {target.Map}:{target.Element} not found.");
        var obstacles = ObstacleUpdates(target, change.State);
        if (obstacles.Length > 0)
            await SessionRegistry.BroadcastToMapAsync(target.Map, new MapObstacleUpdateEvent(obstacles));
        if (change.State != 1) return;
        var cells = target.Cells.Concat(target.Obstacles).ToHashSet();
        var passages = InteractiveRegistry.OnMap(target.Map)
            .Where(i => i.Element.Gfx == 3507 && i.Element.Id != target.Element && cells.Contains(i.Element.Cell) &&
                        i.Actions.Any(a => a.Kind == InteractiveActionKind.Teleport) &&
                        !PlateGates.IsGateElement(target.Map, i.Element.Id)).ToArray();
        await SessionRegistry.SendToAsync(SessionRegistry.OnMap(target.Map), async viewer =>
        {
            using var scope = SessionContext.Push(viewer);
            foreach (var passage in passages)
                await viewer.SendAsync(new InteractiveElementUpdatedEvent(MapInteractiveMessages.Registered(passage, viewer.AccountId).Element));
        });
    }
}
