using System.Numerics;
using System.Text.Json.Serialization;

namespace SentinelRewind;

internal enum Moment
{
    Session, Zone, DutyWindow, DutyEntered, DutyStarted, DutyWipe, DutyRestarted, DutyCompleted, DutyLeft,
    JobChanged, Position, Jumped, Landed, JumpStalled, Mounted, Dismounted, MovementStarted, MovementStopped, TargetChanged, Vitals, Death, Revived,
    CombatStarted, CombatEnded, CastStarted, CastEnded, RequestAccepted, RequestRejected,
    ActionEffect, StatusGained, StatusChanged, StatusLost, ActionFeedUnavailable, ActionFeedOverflow
}
internal readonly record struct RuntimeInfo(string Language,string GameVersion,string DalamudVersion,TimeSpan UtcOffset,ActionFeed Feed,bool GroundRequests);
internal enum DutyPanel { AOZContentBriefing, AOZContentResult, ContentsFinderConfirm }

internal sealed class PanelStates
{
    private int visible;
    internal bool Changed(DutyPanel panel, bool shown)
    {
        int bit=1<<(int)panel;
        bool before=(visible&bit)!=0;
        visible=shown?visible|bit:visible&~bit;
        return before!=shown;
    }

    internal void Clear() => visible=0;
}

internal enum Participant { None, Self, Target, Other, Enemy }
// Compare the elapsed observation to the time still on the bar at first sight.
// An already half-finished cast should never be mistaken for an interruption.
internal readonly record struct CastState(uint Row,byte Type,long Start,int Expected,bool Hostile)
{
    internal static int Remaining(float total,float current)
    {
        if (!float.IsFinite(total) || !float.IsFinite(current) || current<0 || current>total || total>600) return 0;
        return (int)Math.Round(1000d*(total-current));
    }
}
internal enum Aim { None, Self, CurrentTarget, Other, Ground }
internal enum AbilityKind { Unknown, AutoAttack, Spell, Weaponskill, Ability, Craft, Gathering, Item, LimitBreak }
internal enum ActionFeed { Sampled, Requests, Effects, RequestsAndEffects }

// Only sheet metadata, numeric measurements and coarse actor roles enter
// history. The transient actor handles never appear in a recorded value.
internal readonly record struct Spot(float X, float Y, float Z, float Heading)
{
    public static Spot? Read(Vector3 p, float heading)
    {
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) || !float.IsFinite(heading))
            return null;
        return new(MathF.Round(p.X,2),MathF.Round(p.Y,2),MathF.Round(p.Z,2),MathF.Round(heading,3));
    }
    public override string ToString() => FormattableString.Invariant($"X {X:0.00}  Y {Y:0.00}  Z {Z:0.00}");
}

internal readonly record struct Resources(uint Hp, uint MaxHp, uint Mp, uint MaxMp, uint Cp, uint Gp);
internal sealed record Area(uint Territory, string Zone, uint Map, uint Duty, string DutyName, string Job, byte Level, uint JobRow=0);
internal readonly record struct Ability(uint Row, string Name, AbilityKind Kind, int BaseCastMs, int BaseRecastMs,
    bool? IsPvP=null, byte? CooldownGroup=null, byte? AdditionalCooldownGroup=null, uint? IconRow=null);
internal readonly record struct EffectTotals(int Targets, long Damage, long Healing, int Hits, int AppliedStatuses)
{
    // The extended value flag adds the high byte on large damage and heals.
    internal static int Amount(ushort value, byte high, byte flags) => value + ((flags & 64) != 0 ? high << 16 : 0);
    internal EffectTotals Add(byte type, ushort value, byte high, byte flags) => type switch
    {
        3 or 5 or 6 => this with { Damage=Damage+Amount(value,high,flags), Hits=Hits+1 },
        4 => this with { Healing=Healing+Amount(value,high,flags) },
        14 or 15 => this with { AppliedStatuses=AppliedStatuses+1 },
        _ => this
    };
}

internal sealed record Gameplay(Moment Event, Area Area, Participant Actor=Participant.Self, Aim Aim=Aim.None,
    Ability? Action=null, int? CastMs=null, EffectTotals? Effects=null, Spot? Location=null,
    Resources? Vitals=null, uint? StatusRow=null, string? Status=null, int? Parameter=null,
    float? DurationSeconds=null, float? Speed=null, bool? Mounted=null, bool? Flying=null,
    bool? InCombat=null, int? Dropped=null, ActionFeed? Feed=null, string? Alias=null, float? Distance=null,
    DutyPanel? Panel=null, bool? Visible=null, uint? MountRow=null, EffectTotals? Received=null,
    int? LatencyMs=null, bool? MovedDuringCast=null, int? ExpectedMs=null, bool? Hostile=null)
{
    [JsonIgnore] public bool EarlyEnd => Event==Moment.CastEnded && ExpectedMs is > 350 && CastMs+350<ExpectedMs;
    [JsonIgnore] public bool IsAction => Event is Moment.CastStarted or Moment.CastEnded or
        Moment.RequestAccepted or Moment.RequestRejected or Moment.ActionEffect;
    [JsonIgnore] public bool IsMovement => Event is Moment.Position or Moment.MovementStarted or Moment.MovementStopped
        or Moment.Zone or Moment.DutyEntered or Moment.DutyLeft or Moment.Mounted or Moment.Dismounted
        or Moment.Jumped or Moment.Landed or Moment.JumpStalled;
    [JsonIgnore] public string Describe
    {
        get
        {
            if (Panel is {} panel) return $"{panel} · {(Visible==true?"shown":"hidden")}";
            if (Action is {} skill)
            {
                string verb=Event switch
                {
                    Moment.RequestAccepted => "Submitted",
                    Moment.RequestRejected => "Rejected",
                    Moment.ActionEffect => "Confirmed",
                    Moment.CastStarted => "Cast started",
                    _ => "Cast ended"
                };
                string line=$"{verb} {skill.Name} #{skill.Row} · {skill.Kind}";
                if (Aim!=Aim.None) line+=" -> "+(Aim==Aim.CurrentTarget ? Alias??"Target" : Aim.ToString());
                if (skill.IsPvP==true) line+=" · PvP";
                if (skill.BaseCastMs==0 && skill.Kind is AbilityKind.Ability or AbilityKind.Weaponskill or AbilityKind.Spell)
                    line+=" · instant base cast";
                if (Distance.HasValue) line+=$" · {Distance:0.0}y";
                if (CastMs is {} ms) line+=$" · {ms} ms";
                if (LatencyMs is {} delay) line+=$" · response {delay} ms";
                if (EarlyEnd) line+=" · early end, possible interruption";
                if (MovedDuringCast==true) line+=" · movement observed";
                if (Received is { Damage:>0 } hit) line+=$" · {hit.Damage:N0} to self";
                if (Received is { Healing:>0 } heal) line+=$" · {heal.Healing:N0} healing to self";
                if (Effects is {} results)
                {
                    if (results.Damage!=0) line+=$" · {results.Damage:N0} damage";
                    if (results.Healing!=0) line+=$" · {results.Healing:N0} healing";
                    if (results.AppliedStatuses>0) line+=$" · {results.AppliedStatuses} statuses";
                    if (results.Targets>1) line+=$" · {results.Targets} targets";
                }
                return line;
            }
            if (StatusRow is {} row)
                return $"{Event} · {Status} #{row}"+(Parameter>0?$" · param {Parameter}":"")+
                    (DurationSeconds>0?$" · {DurationSeconds:0.0}s":"");
            if (Event==Moment.ActionFeedOverflow) return $"{Dropped} action observations dropped";
            if (Event==Moment.ActionFeedUnavailable) return $"Available action feed · {Feed}";
            if (Event==Moment.TargetChanged) return $"Target changed · {Alias??Aim.ToString()}"+(Distance.HasValue?$" · {Distance:0.0}y":"");
            if (IsMovement && Event is not (Moment.Zone or Moment.DutyEntered or Moment.DutyLeft) && Location is {} p)
                return $"{Event} · {p}"+(Speed.HasValue?$" · {Speed:0.0} y/s":"")+
                    (Distance.HasValue?$" · {Alias??"Target"} {Distance:0.0}y":"");
            if (Event==Moment.Vitals && Vitals is {} v)
                return $"{Area.Job} · HP {v.Hp}/{v.MaxHp} · MP {v.Mp}/{v.MaxMp} · CP {v.Cp} · GP {v.Gp}";
            return $"{Event} · {Area.Job} {Area.Level} · {Area.Zone}"+(Area.Duty>0?" · "+Area.DutyName:"")+
                (Location is {} spot?$" · {spot}":"");
        }
    }
}

internal readonly record struct ActionNote(DateTime Utc, Moment Event, Participant Actor, Aim Aim,
    byte Type, uint Row, EffectTotals? Totals=null, string? Alias=null, EffectTotals? Received=null,
    ushort Sequence=0, long Tick=0);

// Never touch sheets, UI or the recorder lock from a game callback. Drop
// excess observations instead of letting a burst grow memory unboundedly.
internal sealed class ActionBuffer
{
    internal const int Limit=512;
    private readonly Queue<ActionNote> queue=new(Limit);
    private readonly Lock gate=new();
    private uint self, target;
    private string? label;
    private int dropped;
    private int epoch;

    internal void Bind(uint player, uint selected, string? alias=null)
    {
        lock (gate)
        {
            if (self!=player || player==0)
            {
                epoch++;
                queue.Clear();
                dropped=0;
            }
            self=player;
            target=selected;
            label=alias;
        }
    }

    internal (uint Self,uint Target,int Epoch,string? Alias) Capture()
    {
        lock (gate) return (self,target,epoch,label);
    }

    internal void Push(ActionNote note,int generation)
    {
        lock (gate)
        {
            if (self==0 || generation!=epoch || note.Row==0) return;
            if (queue.Count>=Limit) { dropped++; return; }
            queue.Enqueue(note);
        }
    }

    internal int Drain(List<ActionNote> output)
    {
        output.Clear();
        lock (gate)
        {
            while (queue.TryDequeue(out var item)) output.Add(item);
            int loss=dropped;
            dropped=0;
            return loss;
        }
    }

    internal static Participant Role(uint actor,uint self,uint target) =>
        self==0 || actor==0 ? Participant.None : actor==self ? Participant.Self :
        actor==target ? Participant.Target : Participant.Other;

    internal static Aim Destination(uint actor,uint self,uint target) =>
        actor is 0 or 0xE0000000 ? Aim.None : actor==self ? Aim.Self :
        actor==target ? Aim.CurrentTarget : Aim.Other;
}

internal sealed class Aliases
{
    private readonly Dictionary<uint,string> known=[];
    private int players, others;

    internal string? Label(uint id,bool player)
    {
        if (id is 0 or 0xE0000000) return null;
        if (known.TryGetValue(id,out var value)) return value;
        if (known.Count>=512) return player?"Player":"Target";
        return known[id]=player?$"Player {++players}":$"Target {++others}";
    }
    internal void Clear()
    {
        known.Clear();
        players=others=0;
    }
}


internal readonly record struct GameCounts(int Submitted, int Rejected, int Confirmed, int Incoming,
    int Positions, int Deaths, int DutyStarts, int Dropped)
{
    internal static GameCounts From(Entry[] entries)
    {
        int submitted=0,rejected=0,confirmed=0,incoming=0,positions=0,deaths=0,duties=0,dropped=0;
        foreach (ref readonly var entry in entries.AsSpan())
        {
            switch (entry.Game)
            {
                case { Event:Moment.RequestAccepted }: submitted++; break;
                case { Event:Moment.RequestRejected }: rejected++; break;
                case { Event:Moment.ActionEffect, Actor:Participant.Self }: confirmed++; break;
                case { Event:Moment.ActionEffect, Aim:Aim.Self }: incoming++; break;
                case { Event:Moment.Position }: positions++; break;
                case { Event:Moment.Death }: deaths++; break;
                case { Event:Moment.DutyStarted }: duties++; break;
                case { Event:Moment.ActionFeedOverflow, Dropped:int loss }: dropped+=loss; break;
            }
        }
        return new(submitted,rejected,confirmed,incoming,positions,deaths,duties,dropped);
    }
}
