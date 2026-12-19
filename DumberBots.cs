using System;
using System.Collections;
using System.Collections.Generic;
using EFT.Interactive;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.AI;
using DrakiaXYZ.BigBrain.Brains;

namespace DumberBots
{
    // v0.0.4: He has a reason now. F11 stays, because it is comedy.
    [BepInPlugin("com.theprodigalgoob.dumberbots", "Dumber Bots", "0.1.11")]
    [BepInDependency("xyz.drakia.bigbrain", "1.5.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        private ConfigEntry<KeyboardShortcut> _key;
        private string _message = "";
        private float _messageUntil;

        private ConfigEntry<int> _chance, _perBot, _perRaid;
        private ConfigEntry<bool> _testMode, _keyEnabled;
        private ConfigEntry<int> _dickChance, _dickMax, _dickGrace;
        private int _dickheads;
        private float _botsSince;
        private int _errors;
        private int _worldId, _raidPlants;
        private float _nextThink;
        private Door[] _doors;
        private Vector3[] _doorPts;
        private readonly Dictionary<int, BotState> _states = new Dictionary<int, BotState>();

        private sealed class BotState
        {
            public int Plants;
            public float RolledFor = -1f;   // one roll per time he loses you
            public bool Born, Dickhead;     // has he been rolled for, and how did it go
            public float NextDickTry;
            public Door LastDoor;           // the last door he walked past, and when
            public float LastDoorTime;
            public int Failed;              // times our layer never got control of him
            public string WhyLast;          // last reason he gave for not trapping, so the diary doesn't repeat itself
            public float PendingUntil;      // he's decided to get even but is still mid-fight; waits for a quiet moment until this time
            public Vector3 PendingPos;      // where he last saw you when he decided
            public bool PendingWide;        // wide door search (mad enough or test mode)
            public Grudge PendingGroup;     // his squad's grudge
        }

        // What a squad remembers about this fight.
        private sealed class Grudge
        {
            public float FightStart, LastContact;
            public int Trapper;     // bot who called dibs on the trap
            public bool Trapped;    // one trap per fight
        }
        private sealed class Death { public float Time; public Vector3 Pos; public object Group; }
        private sealed class Trap { public float Time; public Vector3 Pos; public string Who; public object Group; }
        private readonly Dictionary<object, Grudge> _grudges = new Dictionary<object, Grudge>();
        private static readonly List<Death> Deaths = new List<Death>();
        private static readonly List<Trap> Traps = new List<Trap>();

        // For a few seconds after a plant we keep an eye on the man who did it, in case he walks into his own work.
        private sealed class Watched { public BotOwner Bot; public Vector3 Wire; public float Until, Next; public string Who; }
        private static readonly List<Watched> Watching = new List<Watched>();
        private static BepInEx.Logging.ManualLogSource Diary;

        // Generic so we don't have to name BSG's damage types; bound to the event in Awake.
        private static void OnSomeoneDied<TDamage, TPart>(Player victim, IPlayer killer, TDamage damage, TPart part)
        {
            try
            {
                if (victim == null) return;
                var pos = victim.Transform.position;
                var vOwner = victim.IsAI ? victim.AIData?.BotOwner : null;
                foreach (var t in Traps)
                    if (Vector3.Distance(t.Pos, pos) < 8f)
                    {
                        var rel = vOwner == null ? "" :
                                  vOwner.name == t.Who ? " That's the man who set it." :
                                  (t.Group != null && ReferenceEquals(vOwner.BotsGroup, t.Group)) ? " That's one of his own squad." : "";
                        Diary.LogInfo($"[Diary] {victim.Profile?.Nickname} died {Vector3.Distance(t.Pos, pos):F0}m from {t.Who}'s trap, {Time.time - t.Time:F0}s after he set it.{rel} Draw your own conclusions.");
                    }

                if (!victim.IsAI) return;
                var owner = victim.AIData?.BotOwner;
                var group = owner != null ? owner.BotsGroup : null;
                var who = $"{victim.Profile?.Nickname} ({(owner != null ? owner.name : "no BotOwner")}, squad {(group != null ? group.Id.ToString() : "NONE")}, members {(group != null ? group.MembersCount : 0)})";
                if (killer == null) { Diary.LogInfo($"[Diary] {who} died, game didn't name a killer. No grudge."); return; }
                if (killer.IsAI)
                {
                    var himself = killer.Profile?.Nickname == victim.Profile?.Nickname;
                    Diary.LogInfo(himself ? $"[Diary] {who} killed himself. Not your problem." : $"[Diary] {who} was killed by another bot, {killer.Profile?.Nickname}. Not your problem.");
                    return;
                }
                if (group == null) { Diary.LogInfo($"[Diary] a player killed {who} but he had no squad to remember it."); return; }
                Deaths.Add(new Death { Time = Time.time, Pos = pos, Group = group });
                Diary.LogInfo($"[Diary] a player killed {who}. His squad will remember that.");
            }
            catch (Exception e) { Diary.LogError(e); }
        }

        private int FriendsLost(BotOwner bot, float now)
        {
            int n = 0, other = 0, far = 0, old = 0;
            foreach (var d in Deaths)
            {
                if (!ReferenceEquals(d.Group, bot.BotsGroup)) other++;
                else if (now - d.Time >= 600f) old++;
                else if (Vector3.Distance(d.Pos, bot.Transform.position) >= 75f) far++;
                else n++;
            }
            var grp = bot.BotsGroup;
            Diary.LogInfo($"[Diary] {bot.name} counting (squad {(grp != null ? grp.Id.ToString() : "NONE")}, members {(grp != null ? grp.MembersCount : 0)}): {n} friends. Ignored {other} other-squad, {far} too far, {old} too long ago.");
            return n;
        }

        private int GrudgeChance(int lost, float fightSeconds)
        {
            var c = (float)_chance.Value;
            if (lost >= 1) c += 25f;
            if (lost >= 2) c += 30f;
            if (lost >= 3) c += 10f * (lost - 2);
            c += Mathf.Min(15f, fightSeconds / 60f * 3f);
            return Mathf.Min(75, Mathf.RoundToInt(c));
        }

        private bool HasDoorNear(Vector3 pos)
        {
            foreach (var door in _doors ?? new Door[0])
            {
                if (door == null) continue;
                var p = DoorPoint(door);
                if (Mathf.Abs(p.y - pos.y) <= 2f && Vector3.Distance(p, pos) < 15f) return true;
            }
            return false;
        }

        private readonly Dictionary<int, string> _why = new Dictionary<int, string>();

        // Says why a man who's fighting a player isn't trapping anything. Only speaks when the answer changes.
        private void No(BotOwner bot, string reason)
        {
            var id = bot.GetInstanceID();
            if (_why.TryGetValue(id, out var last) && last == reason) return;
            _why[id] = reason;
            Diary.LogInfo($"[Diary] {bot.name} isn't trapping: {reason}");
        }

        // Between raids we must not hold on to anything from the last one, or the game can't free the bots, squads and doors.
        private void LetGoOfTheRaid()
        {
            _worldId = 0;
            _states.Clear();
            _grudges.Clear();
            _why.Clear();
            Deaths.Clear();
            Traps.Clear();
            Watching.Clear();
            Jobs.All.Clear();
            Jobs.Stuck.Clear();
            Jobs.Cooldown.Clear();
            SainLegs.Reset();
            _doors = null;
            _doorPts = null;
            _raidPlants = 0;
            _dickheads = 0;
            _botsSince = 0f;
        }

        private void Think()
        {
            if (!Singleton<GameWorld>.Instantiated)
            {
                if (_worldId != 0) LetGoOfTheRaid();   // raid is over: drop every bot, squad and door we were holding
                return;
            }
            var world = Singleton<GameWorld>.Instance;
            if (world.MainPlayer == null) return;
            if (world.GetInstanceID() != _worldId)
            {
                _worldId = world.GetInstanceID();
                _states.Clear();
                _grudges.Clear();
                _why.Clear();
                Deaths.Clear();
                Traps.Clear();
                Watching.Clear();
                Jobs.All.Clear();
            Jobs.Stuck.Clear();
            Jobs.Cooldown.Clear();
            SainLegs.Reset();
                _raidPlants = 0;
                _dickheads = 0;
                _botsSince = 0f;
                _doors = UnityEngine.Object.FindObjectsOfType<Door>();
                _doorPts = _doors.Select(d => d == null ? Vector3.zero : DoorPoint(d)).ToArray();
            }

            var now = Time.time;
            for (var i = Watching.Count - 1; i >= 0; i--)
            {
                var w = Watching[i];
                if (w.Bot == null || w.Bot.IsDead || now > w.Until) { Watching.RemoveAt(i); continue; }
                if (now < w.Next) continue;
                w.Next = now + 1f;
                Jobs.All.TryGetValue(w.Bot.GetInstanceID(), out var wj);
                var wEnemy = w.Bot.Memory?.GoalEnemy;
                Diary.LogInfo($"[Diary] watching {w.Who}: {Vector3.Distance(w.Bot.Transform.position, w.Wire):F1}m from his own wire, job={(wj != null ? wj.Phase.ToString() : "none")}, enemy={(wEnemy == null ? "none" : wEnemy.IsVisible ? "sees you" : "knows of you")}, layer={ActiveLayer(w.Bot)}");
            }
            foreach (var player in world.AllAlivePlayersList.ToArray())
            {
                if (player == null || !player.IsAI) continue;
                var bot = player.AIData?.BotOwner;
                if (bot == null || bot.IsDead) continue;

                var id = bot.GetInstanceID();
                if (!_states.TryGetValue(id, out var st)) _states[id] = st = new BotState();
                TrackDoor(bot, st, now);

                if (Jobs.All.TryGetValue(id, out var running))
                {
                    if (now - running.Created > 25f) Jobs.End(bot, "took too long");
                    else if (!running.TookOver && now - running.Created > 4f)
                    {
                        Logger.LogInfo($"[DumberBots] {bot.name}: the layer actually in charge of him is: {ActiveLayer(bot)}");
                        Jobs.End(bot, "our layer never got control of him");
                        st.Failed++;
                        st.NextDickTry = now + 45f;   // don't hammer him every few seconds
                        if (st.Dickhead && st.Failed >= 3)
                        {
                            st.Dickhead = false;
                            Diary.LogInfo($"[Diary] {bot.name} gave up being a dickhead: something keeps overriding him.");
                        }
                    }
                    continue;
                }

                if (st.PendingUntil > 0f)
                {
                    if (now > st.PendingUntil || st.PendingGroup == null)
                    {
                        Diary.LogInfo($"[Diary] {bot.name} never got a quiet moment to do it. Dropped it.");
                        if (st.PendingGroup != null && st.PendingGroup.Trapper == id) st.PendingGroup.Trapper = 0;
                        st.PendingUntil = 0f; st.PendingGroup = null;
                    }
                    else
                    {
                        var layerNow = ActiveLayer(bot);
                        if (layerNow.Contains("Combat") || layerNow.Contains("Avoid Threat") || (bot.Memory != null && bot.Memory.IsUnderFire)) continue;   // still in the thick of it
                        var pg = st.PendingGroup;
                        st.PendingUntil = 0f; st.PendingGroup = null;
                        Diary.LogInfo($"[Diary] {bot.name} has lost you and finally caught his breath.");
                        if (!StartGrudgeJob(bot, st, pg, st.PendingPos, st.PendingWide))
                        {
                            Diary.LogInfo($"[Diary] {bot.name} wanted to, but there's nowhere he can actually walk to and do it.");
                            if (pg.Trapper == id) pg.Trapper = 0;
                        }
                        continue;
                    }
                }

                if (_botsSince <= 0f) _botsSince = now;
                var enemy = bot.Memory?.GoalEnemy;
                if (enemy == null && bot.Memory != null) { BeADickhead(bot, st, now); continue; }
                if (enemy == null || enemy.Person == null || enemy.Person.IsAI) continue;

                object group = bot.BotsGroup != null ? (object)bot.BotsGroup : bot;
                if (!_grudges.TryGetValue(group, out var g)) _grudges[group] = g = new Grudge { FightStart = now, LastContact = now };
                if (now - g.LastContact > 180f) { g.FightStart = now; g.Trapped = false; g.Trapper = 0; }
                if (enemy.IsVisible || bot.Memory.IsUnderFire) g.LastContact = now;
                if (enemy.IsVisible) { No(bot, "he can see you"); continue; }
                if (g.Trapped) { No(bot, "his squad already set their trap this fight"); continue; }
                if (g.Trapper != 0 && g.Trapper != id && (Jobs.All.ContainsKey(g.Trapper) || (_states.TryGetValue(g.Trapper, out var dibs) && dibs.PendingUntil > now))) { No(bot, "his buddy is already doing it"); continue; }   // somebody else is already on it
                if (st.Plants >= _perBot.Value) { No(bot, "he already did his one"); continue; }
                if (Jobs.Cooldown.TryGetValue(id, out var coolG) && now < coolG) { No(bot, "he got stuck last time, giving it a minute"); continue; }
                if (_raidPlants + Jobs.All.Count >= _perRaid.Value) { No(bot, "raid cap reached"); continue; }
                if (bot.Memory.IsUnderFire) { No(bot, "he's being shot at"); continue; }

                var seen = enemy.PersonalLastSeenTime;
                if (seen <= 0f) { No(bot, "he knows about you but has never personally seen you"); continue; }
                if (seen == st.RolledFor) continue;
                var lost = now - seen;
                if (lost < 4f) { No(bot, "he only just lost you"); continue; }
                if (lost > 30f) { No(bot, "he lost you over 30s ago, moment's gone"); continue; }
                var dist = Vector3.Distance(bot.Transform.position, enemy.EnemyLastPosition);
                if (dist < 6f) { No(bot, "he's within 6m of where he last saw you"); continue; }
                if (dist > 50f) { No(bot, "he's over 50m from where he last saw you"); continue; }
                if (!HasFrag(bot)) { No(bot, "he has no frag grenade"); continue; }
                if (ActiveLayer(bot).Contains("Avoid Threat")) { No(bot, "SAIN has him avoiding a threat"); continue; }

                st.RolledFor = seen;
                var friends = FriendsLost(bot, now);
                var fight = now - g.FightStart;
                if (friends < 2 && !_testMode.Value && !HasDoorNear(bot.Transform.position))
                {
                    Diary.LogInfo($"[Diary] {bot.name} lost a player. No door, no theory, not mad enough. Moving on.");
                    continue;
                }
                var odds = GrudgeChance(friends, fight);
                if (!_testMode.Value && UnityEngine.Random.Range(0, 100) >= odds)
                {
                    Diary.LogInfo($"[Diary] {bot.name}: friends lost {friends}, fight {fight:F0}s, odds {odds}%. He chose peace.");
                    continue;
                }
                Diary.LogInfo($"[Diary] {bot.name}: friends lost {friends}, fight {fight:F0}s, odds {odds}%. He chose violence.");

                var wide = friends >= 2 || _testMode.Value;
                var layerNow2 = ActiveLayer(bot);
                if (layerNow2.Contains("Combat"))
                {
                    // SAIN's combat layer outranks ours. Hold the grudge and wait until he's lost you.
                    st.PendingUntil = now + 60f;
                    st.PendingPos = enemy.EnemyLastPosition;
                    st.PendingWide = wide;
                    st.PendingGroup = g;
                    g.Trapper = id;
                    Diary.LogInfo($"[Diary] {bot.name} is still in the thick of it. He'll hold the grudge and wait for a quiet moment.");
                    continue;
                }
                if (!StartGrudgeJob(bot, st, g, enemy.EnemyLastPosition, wide))
                    Diary.LogInfo($"[Diary] {bot.name} wanted to, but there's nowhere he can actually walk to and do it.");
            }
        }

        // Turns a grudge into a job: finds the door, calls dibs for the squad, and sets up what happens when he plants.
        private bool StartGrudgeJob(BotOwner bot, BotState st, Grudge g, Vector3 lastSeen, bool wide)
        {
            var id = bot.GetInstanceID();
            var job = MakeJob(bot, lastSeen, st, wide);
            if (job == null) return false;
            g.Trapper = id;
            var inner = job.Plant;
            job.Plant = () =>
            {
                var ok = inner();
                if (ok)
                {
                    g.Trapped = true;
                    Traps.Add(new Trap { Time = Time.time, Pos = job.Wire, Who = bot.name, Group = bot.BotsGroup });
                    Watching.Add(new Watched { Bot = bot, Wire = job.Wire, Who = bot.name, Until = Time.time + 15f });
                    Diary.LogInfo($"[Diary] {bot.name} trapped {job.Where}. That's the squad's one trap for this fight.");
                }
                return ok;
            };
            Jobs.All[id] = job;
            Logger.LogInfo($"[DumberBots] {bot.name} has had an idea. distance={Vector3.Distance(bot.Transform.position, lastSeen):F0}m target={job.Where}");
            return true;
        }

        // Remembers the last door he walked right past. That's the door he can trap behind him.
        private void TrackDoor(BotOwner bot, BotState st, float now)
        {
            if (_doors == null || _doorPts == null) return;
            var p = bot.Transform.position;
            for (var i = 0; i < _doors.Length; i++)
            {
                if (_doors[i] == null) continue;
                var dp = _doorPts[i];
                if (Mathf.Abs(dp.y - p.y) > 2f) continue;
                if ((dp - p).sqrMagnitude < 2.25f) { st.LastDoor = _doors[i]; st.LastDoorTime = now; }
            }
        }

        // Some men are just like this. But even they need a reason: the door they just came through.
        private void BeADickhead(BotOwner bot, BotState st, float now)
        {
            var test = _testMode.Value;
            if (now - _botsSince < (test ? 30f : _dickGrace.Value * 60f)) return;
            if (now < st.NextDickTry) return;
            var myId = bot.GetInstanceID();
            if (Jobs.Cooldown.TryGetValue(myId, out var coolUntil) && now < coolUntil) return;
            if (st.Dickhead && Jobs.Stuck.TryGetValue(myId, out var stuckN) && stuckN >= 3)
            {
                st.Dickhead = false;
                Diary.LogInfo($"[Diary] {bot.name} gave up being a dickhead: he keeps getting stuck on the way.");
                return;
            }

            if (!st.Born)
            {
                if (_dickheads >= (test ? 4 : _dickMax.Value)) return;
                // No grenade, no roll. Don't spend a dickhead on a man who couldn't do anything with it. Ask again later; he may loot one.
                if (!HasFrag(bot)) { st.NextDickTry = now + 30f; return; }
                st.Born = true;
                var personality = SainLegs.Personality(bot);
                float chance = test ? 50f : _dickChance.Value;
                if (personality == "Rat") chance *= 3f;
                st.Dickhead = UnityEngine.Random.Range(0f, 100f) < chance;
                if (!st.Dickhead) return;
                _dickheads++;
                Diary.LogInfo($"[Diary] {bot.name} is a dickhead. (personality: {personality})");
            }
            if (!st.Dickhead || st.Plants >= _perBot.Value) return;

            st.NextDickTry = now + 20f;
            if (_raidPlants + Jobs.All.Count >= _perRaid.Value) { Why(bot, st, "the raid has hit its trap limit"); return; }
            if (bot.Memory.IsUnderFire) { Why(bot, st, "he's being shot at"); return; }
            if (ActiveLayer(bot).Contains("Avoid Threat")) { Why(bot, st, "SAIN has him avoiding a threat"); return; }
            if (!HasFrag(bot)) { Diary.LogInfo($"[Diary] {bot.name} would like to be a dickhead but has no grenade."); st.NextDickTry = now + 90f; return; }

            // Motive: he went through a door a little while ago and has moved on. Trap it behind him.
            var since = now - st.LastDoorTime;
            st.NextDickTry = now + 4f;   // door moments are short, so look often (the grenade check above only ran at its own pace)
            if (st.LastDoor == null) { Why(bot, st, "he hasn't been through a door yet"); return; }
            if (since < 3f) { Why(bot, st, "he's only just come through his last door"); return; }
            if (since > 45f) { Why(bot, st, "his last door was too long ago"); return; }
            var doorIdx = Array.IndexOf(_doors, st.LastDoor);
            if (doorIdx < 0) { Why(bot, st, "his last door isn't in the door list"); return; }
            if (Vector3.Distance(_doorPts[doorIdx], bot.Transform.position) < 2.5f) { Why(bot, st, "he's still standing at his last door"); return; }

            var doorPt = _doorPts[doorIdx];
            var here = bot.Transform.position;
            if (DoorTaken(doorPt)) { Why(bot, st, "that door's already trapped"); return; }
            if (Mathf.Abs(doorPt.y - here.y) > 2f) { Why(bot, st, "he's already on a different floor from that door"); return; }
            if (Vector3.Distance(doorPt, here) >= 15f) { Why(bot, st, "he's already more than 15m past that door"); return; }
            var job = MakeJob(bot, null, st, false, st.LastDoor);
            if (job == null) { Why(bot, st, "no walkable spot behind that door (blocked, or a walk over 22m)"); return; }
            if (!Physics.Raycast(job.Stand + Vector3.up * 1.2f, Vector3.up, 12f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) { Why(bot, st, "that door is outdoors"); return; }   // indoors only
            st.WhyLast = null;

            var inner = job.Plant;
            job.Plant = () =>
            {
                var ok = inner();
                if (ok)
                {
                    Traps.Add(new Trap { Time = Time.time, Pos = job.Wire, Who = bot.name, Group = bot.BotsGroup });
                    Watching.Add(new Watched { Bot = bot, Wire = job.Wire, Who = bot.name, Until = Time.time + 15f });
                    Diary.LogInfo($"[Diary] {bot.name} trapped the door he'd just come through. ({job.Where})");
                }
                return ok;
            };
            Jobs.All[bot.GetInstanceID()] = job;
            Logger.LogInfo($"[DumberBots] {bot.name} is bored. target={job.Where}");
        }

        // Somebody already trapped this door, or is walking over to do it. One trap per door.
        private static bool DoorTaken(Vector3 doorPoint)
        {
            foreach (var t in Traps) if (Vector3.Distance(t.Pos, doorPoint) < 2.5f) return true;
            foreach (var j in Jobs.All.Values) if (Vector3.Distance(j.Wire, doorPoint) < 2.5f) return true;
            return false;
        }

        // Which BigBrain layer is running him right now. All reflection, so if BSG renamed it we just say we can't tell.
        private static string ActiveLayer(BotOwner bot)
        {
            try
            {
                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var brain = typeof(BotOwner).GetProperty("Brain", all)?.GetValue(bot) ?? typeof(BotOwner).GetField("Brain", all)?.GetValue(bot);
                if (brain == null) return "can't tell (no Brain)";
                var baseBrain = brain.GetType().GetProperty("BaseBrain", all)?.GetValue(brain) ?? brain.GetType().GetField("BaseBrain", all)?.GetValue(brain);
                foreach (var o in new[] { baseBrain, brain })
                {
                    if (o == null) continue;
                    var m = o.GetType().GetMethod("ActiveLayerName", all, null, Type.EmptyTypes, null);
                    if (m != null) return m.Invoke(o, null)?.ToString() ?? "null";
                }
                return "can't tell (no ActiveLayerName)";
            }
            catch (Exception e) { return "can't tell (" + e.GetType().Name + ")"; }
        }

        // A dickhead who doesn't trap says why, once per reason, so the diary can tell us which rule is too strict.
        private static void Why(BotOwner bot, BotState st, string why)
        {
            if (st.WhyLast == why) return;
            st.WhyLast = why;
            Diary.LogInfo($"[Diary] {bot.name} is a dickhead but isn't trapping: {why}.");
        }

        private static bool HasFrag(BotOwner bot)
        {
            var type = typeof(BotOwner).GetProperty("MinesData");
            var mines = type.GetValue(bot);
            if (mines == null) return false;
            return (bool)type.PropertyType.GetMethod("GetFirstFragGrenade").Invoke(mines, new object[] { null });
        }

        private const float MaxWalk = 22f;

        // Can he actually get there on foot, without a hike?
        private static bool Walkable(Vector3 from, Vector3 to, out float length)
        {
            length = 0f;
            if (!NavMesh.SamplePosition(from, out var a, 1.5f, NavMesh.AllAreas)) return false;
            var path = new NavMeshPath();
            if (!NavMesh.CalculatePath(a.position, to, NavMesh.AllAreas, path)) return false;
            if (path.status != NavMeshPathStatus.PathComplete) return false;
            var c = path.corners;
            for (var i = 1; i < c.Length; i++) length += Vector3.Distance(c[i - 1], c[i]);
            return length <= MaxWalk;
        }

        private static bool Spot(Vector3 from, Vector3 threat, Vector3 center, float offset,
                                 out Vector3 dir, out Vector3 wire, out Vector3 stand, out float walk)
        {
            walk = 0f;
            dir = threat - center;
            dir.y = 0f;
            dir = dir.sqrMagnitude < 0.01f ? Vector3.forward : dir.normalized;
            wire = center + dir * offset;
            if (Physics.Raycast(wire + Vector3.up * 0.5f, Vector3.down, out var hit, 4f,
                                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                wire = hit.point;
            stand = wire - dir * 1.3f;   // he works from his side of the wire
            if (!NavMesh.SamplePosition(stand, out var nav, 1.5f, NavMesh.AllAreas)) return false;
            stand = nav.position;
            return Walkable(from, stand, out walk);
        }

        // No threat (a dickhead) means: pretend somebody might come through from the other side of the door.
        private Job MakeJob(BotOwner bot, Vector3? threatPos, BotState st, bool allowStanding, Door onlyDoor = null)
        {
            var pos = bot.Transform.position;
            var found = new List<KeyValuePair<float, Door>>();
            foreach (var door in _doors ?? new Door[0])
            {
                if (door == null) continue;
                if (onlyDoor != null && door != onlyDoor) continue;
                var p = DoorPoint(door);
                if (DoorTaken(p)) continue;
                if (Mathf.Abs(p.y - pos.y) > 2f) continue;
                var d = Vector3.Distance(p, pos);
                if (d >= 15f) continue;
                if (!Spot(pos, threatPos ?? 2f * p - pos, p, 0.9f, out _, out _, out _, out var walk)) continue;
                found.Add(new KeyValuePair<float, Door>(walk, door));   // sorted by walking distance
            }
            found.Sort((x, y) => x.Key.CompareTo(y.Key));

            var center = pos;
            var where = "where he stood";
            var isDoor = found.Count > 0;
            if (isDoor)
            {
                // Sometimes he skips the obvious door and traps your clever one.
                var pick = found.Count > 1 && onlyDoor == null && UnityEngine.Random.value < 0.35f ? 1 : 0;
                center = DoorPoint(found[pick].Value);
                where = (pick == 1 ? "FLANK door " : "door ") + found[pick].Value.name + $" ({found[pick].Key:F0}m walk)";
            }
            else if (!allowStanding) return null;

            var threat = threatPos ?? 2f * center - pos;
            if (!Spot(pos, threat, center, isDoor ? 0.9f : 1.2f, out var dir, out var wire, out var stand, out _)) return null;
            var exit = stand - dir * 7f;
            if (NavMesh.SamplePosition(exit, out var nav2, 4f, NavMesh.AllAreas)) exit = nav2.position;

            return new Job
            {
                Created = Time.time, Where = where, Wire = wire, Stand = stand, Exit = exit,
                Side = Vector3.Cross(Vector3.up, dir) * 0.75f,
                Plant = () =>
                {
                    var type = typeof(BotOwner).GetProperty("MinesData");
                    var plant = type.PropertyType.GetMethods().First(m => m.Name == "PlantHereNow" && m.GetParameters().Length == 2);
                    var side = Vector3.Cross(Vector3.up, dir) * 0.75f;
                    var ok = (bool)plant.Invoke(type.GetValue(bot), new object[] { wire - side, wire + side });
                    if (ok) { st.Plants++; _raidPlants++; }
                    var loc = ok ? Locate(wire) : "";
                    Logger.LogInfo($"[DumberBots] {bot.name} plant ok={ok} at {where}, raid total={_raidPlants}. {loc}");
                    if (_testMode.Value) Say(ok ? $"Someone did a crime. {loc}" : "Someone failed to do a crime");
                    return ok;
                }
            };
        }

        // "near ZoneDormitory, 60m north-east of you". Zone names are BSG's bot spawn zones, so they're big and only roughly right.
        private static Type _zoneType;
        private static string Locate(Vector3 spot)
        {
            try
            {
                var s = "";
                if (_zoneType == null)
                    _zoneType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("EFT.BotZone", false)).FirstOrDefault(x => x != null);
                if (_zoneType != null)
                {
                    var nameP = _zoneType.GetProperty("NameZone");
                    var centerP = _zoneType.GetProperty("CenterOfSpawnPoints");
                    string best = null; var bestD = 1e9f;
                    foreach (var z in UnityEngine.Object.FindObjectsOfType(_zoneType))
                    {
                        var c = (Vector3)centerP.GetValue(z);
                        if (c == Vector3.zero) continue;
                        var d = Vector3.Distance(c, spot);
                        if (d < bestD) { bestD = d; best = (string)nameP.GetValue(z); }
                    }
                    if (best != null) s = $"Near {best} (zone centre {bestD:F0}m away). ";
                }
                var me = Singleton<GameWorld>.Instance.MainPlayer;
                if (me != null)
                {
                    var d = spot - me.Transform.position; d.y = 0f;
                    var names = new[] { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
                    var idx = Mathf.RoundToInt(Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg / 45f); idx = (idx % 8 + 8) % 8;
                    s += $"{d.magnitude:F0}m {names[idx]} of you.";
                }
                return s;
            }
            catch (Exception e) { return "(couldn't work out where: " + e.Message + ")"; }
        }

        private static Vector3 DoorPoint(Door door)
        {
            var col = door.GetComponentInChildren<Collider>();
            return col != null ? col.bounds.center : door.transform.position;
        }

        private void Awake()
        {
            _key = Config.Bind("Test", "Plant key", new KeyboardShortcut(KeyCode.F11),
                "Look at a bot and press this to make him try to plant a tripwire.");
            _chance = Config.Bind("Brain", "Base chance percent", 8,
                new ConfigDescription("Chance with no grudge at all. Dead friends and a long fight add to this, up to 75.", new AcceptableValueRange<int>(0, 100)));
            _keyEnabled = Config.Bind("Test", "Enable plant key", false, "Turns the F11 button on. Off by default so nobody blows the operation.");
            Diary = Logger;
            try
            {
                var ev = typeof(Player).GetEvent("OnPlayerDeadStatic", BindingFlags.Public | BindingFlags.Static);
                var args = ev.EventHandlerType.GetGenericArguments();
                var handler = typeof(Plugin).GetMethod(nameof(OnSomeoneDied), BindingFlags.NonPublic | BindingFlags.Static)
                                            .MakeGenericMethod(args[2], args[3]);
                ev.AddEventHandler(null, Delegate.CreateDelegate(ev.EventHandlerType, handler));
                Logger.LogInfo("[DumberBots] listening for dead friends");
            }
            catch (Exception e) { Logger.LogError("[DumberBots] couldn't listen for deaths, grudges will be weak: " + e); }
            _perBot = Config.Bind("Brain", "Max traps per bot (grudges)", 1);
            _perRaid = Config.Bind("Brain", "Max traps per raid", 10);
            _testMode = Config.Bind("Test", "Test mode", false,
                "100% chance, and tells you on screen when one gets planted.");
            _dickChance = Config.Bind("Dickheads", "Dickhead chance percent", 3,
                new ConfigDescription("Chance that a bot is just like that. Rats get triple.", new AcceptableValueRange<int>(0, 100)));
            _dickMax = Config.Bind("Dickheads", "Max dickheads per raid", 2, "How many of these men one raid can support.");
            _dickGrace = Config.Bind("Dickheads", "Minutes before they start", 4, "So nobody eats a wire straight out of spawn. Test mode makes this 30 seconds.");
            Jobs.Log = Logger;
            var brains = new List<string> { "PMC", "PmcBear", "PmcUsec", "Assault", "CursAssault", "ExUsec" };
            // 75: above SAIN combat (20-24), below SAIN avoid-threat (80) and flashed (85).
            BrainManager.AddCustomLayer(typeof(TrapLayer), brains, 75);
            Logger.LogInfo("Dumber Bots 0.1.11 loaded. Makes the bots dumber.");
        }

        private void Say(string text)
        {
            _message = text;
            _messageUntil = Time.unscaledTime + 8f;
            Logger.LogInfo("[DumberBots] " + text);
        }

        private void OnGUI()
        {
            if (Time.unscaledTime < _messageUntil)
                GUI.Box(new Rect(20, 120, 620, 28), _message);
        }

        private void Update()
        {
            if (_errors < 5 && Time.time >= _nextThink)
            {
                _nextThink = Time.time + 0.5f;
                try { Think(); }
                catch (Exception e)
                {
                    _nextThink = Time.time + 10f;
                    Logger.LogError(e);
                    if (++_errors == 5) Logger.LogError("[DumberBots] 5 errors, shutting up until the game restarts.");
                }
            }

            if (!_keyEnabled.Value || !_key.Value.IsDown()) return;
            try { TryPlant(); }
            catch (Exception e)
            {
                Say("It exploded (not in the good way). Send Claude the log.");
                Logger.LogError(e);
            }
        }

        private void TryPlant()
        {
            var cam = Camera.main;
            if (!Singleton<GameWorld>.Instantiated || cam == null) { Say("Get in a raid first."); return; }

            BotOwner bot = null;
            var best = 20f; // degrees from crosshair
            foreach (var player in Singleton<GameWorld>.Instance.AllAlivePlayersList)
            {
                if (player == null || !player.IsAI) continue;
                var owner = player.AIData?.BotOwner;
                if (owner == null || owner.IsDead) continue;
                var to = player.Transform.position + Vector3.up - cam.transform.position;
                if (to.magnitude > 80f) continue;
                var angle = Vector3.Angle(cam.transform.forward, to);
                if (angle < best) { best = angle; bot = owner; }
            }
            if (bot == null) { Say("No bot near your crosshair. (Host or solo only.)"); return; }

            var prop = typeof(BotOwner).GetProperty("MinesData");
            object mines = prop.GetValue(bot);
            Logger.LogInfo($"[DumberBots] bot={bot.name} hadMinesData={mines != null}");
            if (mines == null)
            {
                mines = Activator.CreateInstance(prop.PropertyType, bot);
                prop.SetValue(bot, mines);
                prop.PropertyType.GetMethod("Activate").Invoke(mines, null);
                Logger.LogInfo("[DumberBots] gave him a new MinesData");
            }

            var type = prop.PropertyType;
            var frag = type.GetMethod("GetFirstFragGrenade");
            var args = new object[] { null };
            var hasFrag = (bool)frag.Invoke(mines, args);
            Logger.LogInfo($"[DumberBots] hasFrag={hasFrag} grenade={args[0]}");

            var pos = bot.Transform.position;
            var side = Vector3.Cross(Vector3.up, cam.transform.forward).normalized * 0.75f;
            var plant = type.GetMethods().First(m => m.Name == "PlantHereNow" && m.GetParameters().Length == 2);
            var ok = (bool)plant.Invoke(mines, new object[] { pos - side, pos + side });

            Say(ok ? "He said yes. Watch him." : $"He refused. Has frag: {hasFrag}. Send Claude the log.");
            if (ok) StartCoroutine(Report(type, mines));
        }

        private IEnumerator Report(Type type, object mines)
        {
            for (var i = 1; i <= 10; i++)
            {
                yield return new WaitForSeconds(1f);
                Logger.LogInfo($"[DumberBots] {i}s planting={type.GetProperty("Planting").GetValue(mines)}");
            }
        }
    }

    // SAIN switches off the game's mover while it thinks one of its combat layers is running, and it only
    // notices a layer has ended when that layer gets asked. We outrank them, so they never get asked.
    // While we have him, we tell SAIN that none of its layers are active. It takes him back by itself after.
    internal static class SainLegs
    {
        private static bool _looked;
        private static MethodInfo _get;
        // One bot whose SAIN isn't ready (still spawning, or a custom faction) must not switch this off for everyone.
        // Each bot gets three tries, and we only complain about the first few.
        private static readonly Dictionary<int, int> _botFails = new Dictionary<int, int>();
        private static int _errorsLogged;

        public static void Reset() { _botFails.Clear(); _errorsLogged = 0; }

        // What kind of man SAIN thinks he is. Only used for flavour and odds, so failing is fine.
        public static string Personality(BotOwner bot)
        {
            try
            {
                if (!_looked) Release(bot);
                var sain = _get?.Invoke(null, new object[] { bot });
                var info = sain?.GetType().GetProperty("Info")?.GetValue(sain);
                return info?.GetType().GetProperty("Personality")?.GetValue(info)?.ToString() ?? "unknown";
            }
            catch { return "unknown"; }
        }

        public static void Release(BotOwner bot)
        {
            var botKey = bot.GetInstanceID();
            if (_botFails.TryGetValue(botKey, out var tries) && tries >= 3) return;
            try
            {
                if (!_looked)
                {
                    _looked = true;
                    var type = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(a => a.GetType("SAIN.Interop.SAINExternal", false)).FirstOrDefault(t => t != null);
                    _get = type?.GetMethod("GetBotComponent", BindingFlags.NonPublic | BindingFlags.Static);
                    Jobs.Log.LogInfo(type == null ? "[DumberBots] no SAIN, legs are ours already"
                                     : _get == null ? "[DumberBots] found SAIN but not GetBotComponent" : "[DumberBots] found SAIN");
                }
                if (_get == null) return;
                var sain = _get.Invoke(null, new object[] { bot });
                var prop = sain?.GetType().GetProperty("ActiveLayer");
                if (prop == null) return;
                var current = prop.GetValue(sain);
                if (current.ToString() == "None") return;
                prop.SetValue(sain, Enum.Parse(prop.PropertyType, "None"));
                Jobs.Log.LogInfo($"[DumberBots] {bot.name}: SAIN still thought he was in {current}. Took his legs back.");
            }
            catch (Exception e)
            {
                _botFails[botKey] = (_botFails.TryGetValue(botKey, out var n) ? n : 0) + 1;
                if (_errorsLogged++ < 5)
                {
                    var root = e.InnerException ?? e;
                    Jobs.Log.LogWarning($"[DumberBots] SAIN wouldn't talk about {bot.name} ({root.GetType().Name}). Skipping only him after 3 tries.");
                }
            }
        }
    }

    internal enum Phase { Walking, Crouching, Leaving }

    internal sealed class Job
    {
        public float Created, PhaseStart, NextMove;
        public bool TookOver, SawDoor;
        public Vector3 StartPos;
        public Phase Phase = Phase.Walking;
        public string Where;
        public Vector3 Wire, Stand, Exit, Side;
        public Func<bool> Plant;
    }

    internal static class Jobs
    {
        public static readonly Dictionary<int, Job> All = new Dictionary<int, Job>();
        public static readonly Dictionary<int, int> Stuck = new Dictionary<int, int>();          // times he took the job and never got anywhere
        public static readonly Dictionary<int, float> Cooldown = new Dictionary<int, float>();   // don't give him another job before this time
        public static BepInEx.Logging.ManualLogSource Log;

        public static bool HumanNear(Vector3 p, float r)
        {
            if (!Singleton<GameWorld>.Instantiated) return false;
            foreach (var pl in Singleton<GameWorld>.Instance.AllAlivePlayersList)
                if (pl != null && !pl.IsAI && Vector3.Distance(pl.Transform.position, p) < r) return true;
            return false;
        }

        public static void End(BotOwner bot, string why)
        {
            if (!All.Remove(bot.GetInstanceID())) return;
            Log.LogInfo($"[DumberBots] {bot.name} is done: {why}");
            if (!bot.IsDead) bot.SetPose(1f);
        }
    }

    internal sealed class TrapLayer : CustomLayer
    {
        public TrapLayer(BotOwner botOwner, int priority) : base(botOwner, priority) { }
        public override string GetName() => "DumberBots : Crimes";
        public override bool IsActive() => Jobs.All.ContainsKey(BotOwner.GetInstanceID());
        public override Action GetNextAction() => new Action(typeof(TrapLogic), "doing a crime");
        public override bool IsCurrentActionEnding() => !Jobs.All.ContainsKey(BotOwner.GetInstanceID());

        public override void Start()
        {
            base.Start();
            BotOwner.PatrollingData?.Pause();
            BotOwner.Mover.Stop();
        }

        public override void Stop()
        {
            base.Stop();
            // Something more important took him (grenade, flashbang). Let him go.
            Jobs.End(BotOwner, "something more important came up");
        }
    }

    internal sealed class TrapLogic : CustomLogic
    {
        public TrapLogic(BotOwner botOwner) : base(botOwner) { }

        public override void Update(CustomLayer.ActionData data)
        {
            var bot = BotOwner;
            if (!Jobs.All.TryGetValue(bot.GetInstanceID(), out var job)) return;
            var now = Time.time;
            if (!job.TookOver) { job.TookOver = true; job.PhaseStart = now; job.StartPos = bot.Transform.position; }

            var enemy = bot.Memory.GoalEnemy;
            if (job.Phase != Phase.Leaving)
            {
                if (bot.Memory.IsUnderFire) { Jobs.End(bot, "he is being shot at"); return; }
                if (enemy != null && enemy.IsVisible) { Jobs.End(bot, "he can see you, deal is off"); return; }
                if (Jobs.HumanNear(bot.Transform.position, 10f)) { Jobs.End(bot, "you're too close, deal is off"); return; }
            }

            SainLegs.Release(bot);
            var pos = bot.Transform.position;
            // We've borrowed his legs, so opening doors in the way is our job too.
            if (job.Phase != Phase.Crouching && bot.DoorOpener != null)
            {
                bot.DoorOpener.ManualUpdate();
                if (bot.DoorOpener.Interacting)
                {
                    if (!job.SawDoor) { job.SawDoor = true; Jobs.Log.LogInfo($"[DumberBots] {bot.name} is opening a door like a grown up"); }
                    return;
                }
            }
            switch (job.Phase)
            {
                case Phase.Walking:
                    if (Vector3.Distance(pos, job.Stand) < 1.2f)
                    {
                        bot.StopMove();
                        job.Phase = Phase.Crouching;
                        job.PhaseStart = now;
                        Jobs.Log.LogInfo($"[DumberBots] {bot.name} arrived and is crouching");
                    }
                    else if (now - job.PhaseStart > 15f)
                    {
                        var botId = bot.GetInstanceID();
                        Jobs.Stuck[botId] = (Jobs.Stuck.TryGetValue(botId, out var sn) ? sn : 0) + 1;
                        Jobs.Cooldown[botId] = now + 60f;   // give it a minute, he's not getting anywhere
                        Jobs.End(bot, $"could not reach the spot. moved {Vector3.Distance(job.StartPos, pos):F1}m, still {Vector3.Distance(pos, job.Stand):F1}m away, height difference {Mathf.Abs(pos.y - job.Stand.y):F1}m, touched a door: {job.SawDoor}");
                    }
                    else if (now >= job.NextMove)
                    {
                        job.NextMove = now + 1f;
                        bot.SetPose(1f);
                        bot.SetTargetMoveSpeed(0.7f);
                        bot.GoToPoint(job.Stand, true, 0.5f, false, false, true, false, false);
                    }
                    break;

                case Phase.Crouching:
                    bot.SetPose(0f);
                    bot.Steering.LookToPoint(job.Wire);
                    if (now - job.PhaseStart < 3f) break;
                    if (!job.Plant()) { Jobs.End(bot, "the plant failed"); return; }
                    job.Phase = Phase.Leaving;
                    job.PhaseStart = now;
                    job.NextMove = 0f;
                    break;

                case Phase.Leaving:
                    if (now - job.PhaseStart > 4f) { Jobs.End(bot, "crime complete, left the scene"); return; }
                    if (now >= job.NextMove)
                    {
                        job.NextMove = now + 1f;
                        bot.SetPose(1f);
                        bot.SetTargetMoveSpeed(1f);
                        bot.GoToPoint(job.Exit, true, 0.5f, false, false, true, false, false);
                    }
                    bot.Steering.LookToPoint(job.Exit + Vector3.up * 1.5f);
                    break;
            }
        }
    }
}
