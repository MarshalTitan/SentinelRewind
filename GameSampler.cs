using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.DutyState;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using SentinelCore.Diagnostics;
using NativeFramework=FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using ActionType=FFXIVClientStructs.FFXIV.Client.Game.ActionType;
using ActionRow=Lumina.Excel.Sheets.Action;

namespace SentinelRewind;

internal sealed partial class Feature
{
    private readonly IGameGui? gui;
    private readonly PanelStates panels=new();
    private readonly IDataManager? data;
    private readonly IDutyState? duty;
    private readonly ActionBuffer actions=new();
    private readonly ActionCapture? feed;
    private readonly List<ActionNote> drained=new(ActionBuffer.Limit);
    private readonly Aliases aliases=new();
    private readonly Dictionary<(byte,uint),Ability> abilities=[];
    private readonly Dictionary<uint,string> statusNames=[];
    private readonly Dictionary<uint,int> statuses=[], currentStatuses=[];
    private Area? area,priorZone;
    private uint owner,job;
    private uint selected;
    private string? alias;
    private Resources? vitals;
    private Spot? location;
    private float? distance;
    private bool mounted,flying,jumping,dead,inCombat,warnedJump;
    private long nextTrail,lastSample,lastMoved,nextStatus,nextVital;
    private CastState selfCast,targetCast;
    private readonly Dictionary<uint,CastState> nearby=new(32);
    private readonly HashSet<uint> observedNpcs=new(32);
    private long nextEnemies;
    private bool selectedNpc;
    private readonly ResponseClock response=new();
    private bool movedWhileCasting;
    private uint? activeMount;

    // Only the local mount sheet id is retained. Passenger and actor identifiers stay outside the recorder.
    private static unsafe uint? LocalMount(IPlayerCharacter local)
    {
        if (local.Address==0) return null;
        var id=((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)local.Address)->Mount.MountId;
        return id>0?(uint)id:null;
    }

    private unsafe RuntimeInfo Runtime()
    {
        string game="Unknown",version="Unknown";
        try
        {
            if (pi!=null)
            {
                version=pi.GetDalamudVersion().Version.ToString();
                var framework=NativeFramework.Instance();
                if (framework!=null) game=framework->GameVersionString;
            }
        }
        catch { }
        return new(client?.ClientLanguage.ToString()??"Unknown",game,version,TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow),
            feed?.Feed??ActionFeed.Sampled,feed?.Ground==true);
    }

    private void ResetSample()
    {
        actions.Bind(0,0);
        selfCast=targetCast=default;
        selectedNpc=false;
        nearby.Clear();
        nextEnemies=0;
        movedWhileCasting=false;
        activeMount=null;
        response.Reset();
        area=null;
        previous=null;
        location=null;
        alias=null;
        distance=null;
        selected=job=0;
        vitals=null;
        nextSample=lastSample=lastMoved=movingUntil=nextTrail=nextStatus=nextVital=0;
        statuses.Clear();
        currentStatuses.Clear();
        drained.Clear();
    }

    private static string Sheet(string? value,string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        string text=value.Replace('\r',' ').Replace('\n',' ').Replace('\t',' ').Trim();
        return text.Length<=96?text:text[..96];
    }

    private Ability Skill(byte type,uint row)
    {
        if (abilities.TryGetValue((type,row),out var known)) return known;
        if (abilities.Count>=2048) abilities.Clear();
        Ability value=new(row,"Action",AbilityKind.Unknown,0,0);
        try
        {
            if ((ActionType)type is ActionType.Action or ActionType.PvPAction && data?.GetExcelSheet<ActionRow>().GetRowOrDefault(row) is {} a)
            {
                var kind=a.ActionCategory.RowId switch
                {
                    1=>AbilityKind.AutoAttack,2=>AbilityKind.Spell,3=>AbilityKind.Weaponskill,
                    4=>AbilityKind.Ability,6=>AbilityKind.Gathering,7=>AbilityKind.Craft,
                    9 or 15=>AbilityKind.LimitBreak,_=>AbilityKind.Unknown
                };
                value=new(row,Sheet(a.Name.ExtractText(),"Action"),kind,a.Cast100ms*100,a.Recast100ms*100,
                    a.IsPvP,a.CooldownGroup,a.AdditionalCooldownGroup,(uint)a.Icon);
            }
            else if ((ActionType)type==ActionType.CraftAction && data?.GetExcelSheet<CraftAction>().GetRowOrDefault(row) is {} craft)
                value=new(row,Sheet(craft.Name.ExtractText(),"Craft action"),AbilityKind.Craft,0,0,IconRow:(uint)craft.Icon);
            else if ((ActionType)type==ActionType.Item)
            {
                uint normal=row is >=1000000 and <2000000 ? row-1000000 : row;
                var item=data?.GetExcelSheet<Item>().GetRowOrDefault(normal);
                value=new(row,Sheet(item?.Name.ExtractText(),"Item"),AbilityKind.Item,0,0,IconRow:(uint?)item?.Icon);
            }
        }
        catch { }
        return abilities[(type,row)]=value;
    }

    private void Record(Gameplay item,DateTime? utc=null) =>
        History.Observe(new(utc??DateTime.UtcNow,SignalSource.Rewind,Observation:Observation.Gameplay,Game:item));

    private void Mark(Moment what,Area? at=null)
    {
        if ((at??area) is {} zone)
            Record(new(what,zone,Location:location,Vitals:vitals,Mounted:mounted,Flying:flying,InCombat:inCombat,
                MountRow:what is Moment.Mounted or Moment.Dismounted?activeMount:null));
    }

    private void OnStarted(IDutyStateEventArgs e)=>MarkDuty(Moment.DutyStarted,e);
    private void OnWipe(IDutyStateEventArgs e)=>MarkDuty(Moment.DutyWipe,e);
    private void OnRestart(IDutyStateEventArgs e)=>MarkDuty(Moment.DutyRestarted,e);
    private void OnComplete(IDutyStateEventArgs e)=>MarkDuty(Moment.DutyCompleted,e);

    private void MarkDuty(Moment kind,IDutyStateEventArgs e)
    {
        if (disposed || !settings.Recording || !settings.MonitorGame || client?.IsLoggedIn!=true) return;
        try
        {
            uint id=e.ContentFinderCondition.RowId;
            if (area!=null && area.Duty==id) Mark(kind);
            else
            {
                var zone=area??new Area(client.TerritoryType,"Loading",client.MapId,0,"","",0);
                Mark(kind,zone with {Duty=id,DutyName=Sheet(e.ContentFinderCondition.ValueNullable?.Name.ExtractText(),"Duty")});
            }
        }
        catch { Observe(Observation.GameUnavailable); }
    }

    private void DrainActions()
    {
        if (area==null) return;
        int lost=actions.Drain(drained);
        foreach (var item in drained)
        {
            var skill=Skill(item.Type,item.Row);
            var latency=settings.MonitorLatency?response.Sample(item,skill):null;
            Record(new(item.Event,area,item.Actor,item.Aim,skill,Received:item.Received,LatencyMs:latency,
                Effects:item.Totals,Location:location,Alias:item.Alias,
                Distance:item.Alias!=null && item.Alias==alias?distance:null),item.Utc);
        }
        if (lost!=0) Record(new(Moment.ActionFeedOverflow,area,Dropped:lost));
    }

    private void Cast(IBattleChara actor,Participant role,long now,ref CastState last)
    {
        bool local=role==Participant.Self;
        uint row=actor.IsCasting?actor.CastActionId:0;

        byte type=(byte)actor.CastActionType;
        if (last.Row==row && (row==0 || type==last.Type)) return;
        string? label=role==Participant.Enemy ? aliases.Label(actor.EntityId,false):alias;
        if (last.Row!=0)
            Record(new(Moment.CastEnded,area!,role,Action:Skill(last.Type,last.Row),
                CastMs:(int)Math.Clamp(now-last.Start,0,int.MaxValue),Location:location,Alias:local?null:label,
                MovedDuringCast:local?movedWhileCasting:null,ExpectedMs:last.Expected,Hostile:last.Hostile));
        if (local) movedWhileCasting=false;
        bool hostile=!local && (actor.StatusFlags&Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile)!=0;
        last=new(row,type,now,CastState.Remaining(actor.TotalCastTime,actor.CurrentCastTime),hostile);
        if (row==0) return;
        Aim aim=ActionBuffer.Destination((uint)actor.CastTargetObjectId,owner,selected);
        Record(new(Moment.CastStarted,area!,role,aim,Skill(type,row),(int)(1000*actor.TotalCastTime),
            Location:location,Alias:!local || aim==Aim.CurrentTarget?label:null,Distance:role==Participant.Enemy?null:distance,Hostile:hostile));
        if (local && (ActionType)type==ActionType.Action && row is 5 or 6)
            Observe(row==5?Observation.TeleportCast:Observation.ReturnCast);
    }

    private void ObserveEnemies(long now,Vector3 origin)
    {
        if (nearby.Count==0 && !inCombat) return;
        if (!settings.MonitorEnemies || !inCombat || client?.IsPvP!=false || objects==null)
        { nearby.Clear(); return; }
        if (now<nextEnemies) return;
        nextEnemies=now+200;
        observedNpcs.Clear();
        try
        {
            foreach (var unit in objects.CharacterManagerObjects)
            {
                if (unit is not IBattleNpc npc || npc.EntityId is 0 or 0xE0000000 || npc.EntityId==selected ||
                    (npc.StatusFlags&Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile)==0 ||
                    Vector3.DistanceSquared(npc.Position,origin)>45*45) continue;
                var id=npc.EntityId;
                if (!nearby.TryGetValue(id,out var previous) && (!npc.IsCasting || nearby.Count>=32)) continue;
                Cast(npc,Participant.Enemy,now,ref previous);
                if (previous.Row==0) nearby.Remove(id);
                else { nearby[id]=previous; observedNpcs.Add(id); }
            }
            // Lost sight is not evidence of a cancelled or completed cast.
            foreach (var id in nearby.Keys)
                if (!observedNpcs.Contains(id)) nearby.Remove(id);
        }
        catch { nearby.Clear(); nextEnemies=now+3000; }
    }

    private void Statuses(IBattleChara player)
    {
        currentStatuses.Clear();
        foreach (var status in player.StatusList)
        {
            uint id=status.StatusId;
            if (id==0) continue;
            int count=status.Param;
            currentStatuses[id]=count;
            bool known=statuses.TryGetValue(id,out int old);
            if (known && count==old) continue;
            if (!statusNames.TryGetValue(id,out var name))
            {
                if (statusNames.Count>=1024) statusNames.Clear();
                statusNames[id]=name=Sheet(data?.GetExcelSheet<Status>().GetRowOrDefault(id)?.Name.ExtractText(),"Status");
            }
            float duration=Math.Abs(status.RemainingTime);
            Record(new(known?Moment.StatusChanged:Moment.StatusGained,area!,StatusRow:id,Status:name,Parameter:count,
                DurationSeconds:float.IsFinite(duration)?MathF.Round(duration,1):null));
        }
        foreach (uint id in statuses.Keys)
            if (!currentStatuses.ContainsKey(id))
                Record(new(Moment.StatusLost,area!,StatusRow:id,Status:statusNames.GetValueOrDefault(id,"Status")));
        statuses.Clear();
        foreach (var (key,value) in currentStatuses) statuses[key]=value;
    }

    // Read visibility only. No UI text, participant lists or addon values.
    private void CheckPanel(DutyPanel panel,string name)
    {
        if (gui==null || area==null) return;
        try
        {
            var addon=gui.GetAddonByName(name,1);
            bool visible=!addon.IsNull && addon.IsVisible;
            if (panels.Changed(panel,visible))
                Record(new(Moment.DutyWindow,area,Panel:panel,Visible:visible));
        }
        catch { /* A missing addon must not interrupt action capture. */ }
    }

    private void Sample(long now)
    {
        var player=objects?.LocalPlayer;
        if (player==null || player.EntityId==0 || client==null || condition==null ||
            condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
        {
            if (area!=null) { DrainActions(); priorZone=area; ResetSample(); }
            return;
        }
        // Actor IDs are scoped to the current instance. Preserve the preceding
        // duty's trail across an ID change. Login and logout clear the journal.
        if (owner!=0 && player.EntityId!=owner)
        {
            if (area!=null) { DrainActions(); priorZone=area; }
            ResetSample();
        }
        owner=player.EntityId;
        bool first=area==null;
        uint territory=client.TerritoryType, map=client.MapId, dutyId=duty?.ContentFinderCondition.RowId??0;
        uint jobId=player.ClassJob.RowId;
        var prior=area??priorZone;
        priorZone=null;
        if (first || area!.Territory!=territory || area.Map!=map || area.Duty!=dutyId || jobId!=job || player.Level!=area.Level)
        {
            string zone=Sheet(data?.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText(),"Territory");
            string dutyName=dutyId==0?"":Sheet(duty?.ContentFinderCondition.ValueNullable?.Name.ExtractText(),"Duty");
            area=new(territory,zone,map,dutyId,dutyName,Sheet(player.ClassJob.ValueNullable?.Abbreviation.ExtractText(),"Job"),player.Level,jobId);
            job=jobId;
        }
        var target=targets?.Target;
        uint currentTarget=target?.EntityId??0;
        var p=player.Position;
        float travel=previous is {} old ? Vector3.Distance(p,old):0;
        bool moved=float.IsFinite(travel) && travel>.05f;
        location=settings.MonitorPositions?Spot.Read(p,player.Rotation):null;
        float gap=target==null?float.NaN:Vector3.Distance(p,target.Position);
        distance=float.IsFinite(gap)?MathF.Round(gap,1):null;
        bool newTarget=currentTarget!=selected;
        if (newTarget)
        {
            if (selectedNpc && targetCast is {Row:>0,Hostile:true} && nearby.Count<32 &&
                settings.MonitorEnemies && inCombat && !client.IsPvP) nearby[selected]=targetCast;
            selected=currentTarget;
            selectedNpc=target is IBattleNpc;
            nearby.Remove(selected,out targetCast);
            alias=selected==owner?"Self":aliases.Label(selected,target is IPlayerCharacter);
        }
        if (settings.MonitorCombat)
        {
            actions.Bind(owner,selected,alias);
            DrainActions();
        }
        var resources=new Resources(player.CurrentHp,player.MaxHp,player.CurrentMp,player.MaxMp,player.CurrentCp,player.CurrentGp);
        bool changed=vitals!=resources;
        vitals=resources;
        bool wasDead=dead,wasCombat=inCombat,wasMounted=mounted,wasJump=jumping;
        dead=player.IsDead;
        inCombat=condition[ConditionFlag.InCombat];
        mounted=condition[ConditionFlag.Mounted];
        flying=condition[ConditionFlag.InFlight];
        jumping=condition[ConditionFlag.Jumping]||condition[ConditionFlag.Jumping61];
        if (prior==null)
        {
            Mark(Moment.Session);
            if (settings.MonitorCombat && (feed?.Feed!=ActionFeed.RequestsAndEffects || !feed.Ground))
                Record(new(Moment.ActionFeedUnavailable,area!,Feed:feed?.Feed??ActionFeed.Sampled));
        }
        if (first || prior!.Territory!=territory || prior.Map!=map) Mark(Moment.Zone);
        if (prior is {Duty:>0} && prior.Duty!=dutyId) Mark(Moment.DutyLeft,prior);
        if (dutyId!=0 && prior?.Duty!=dutyId) Mark(Moment.DutyEntered);
        if (prior!=null && prior.Job!=area!.Job) Mark(Moment.JobChanged);
        if (wasDead!=dead && prior!=null) Mark(dead?Moment.Death:Moment.Revived);
        if (wasCombat!=inCombat && !first) Mark(inCombat?Moment.CombatStarted:Moment.CombatEnded);
        if (mounted && (first || !wasMounted || activeMount==null)) activeMount=LocalMount(player);
        if (wasMounted!=mounted && !first || mounted && first) Mark(mounted?Moment.Mounted:Moment.Dismounted);
        if (!mounted) activeMount=null;
        if (wasJump!=jumping && !first) Mark(jumping?Moment.Jumped:Moment.Landed);
        CheckPanel(DutyPanel.AOZContentBriefing,nameof(DutyPanel.AOZContentBriefing));
        CheckPanel(DutyPanel.AOZContentResult,nameof(DutyPanel.AOZContentResult));
        CheckPanel(DutyPanel.ContentsFinderConfirm,nameof(DutyPanel.ContentsFinderConfirm));
        if (newTarget)
            Record(new(Moment.TargetChanged,area!,Aim:ActionBuffer.Destination(selected,owner,selected),
                Location:location,Alias:alias,Distance:distance));
        if (changed || now>=nextVital)
        {
            Mark(Moment.Vitals);
            nextVital=now+10_000;
        }
        if (moved)
        {
            if (movingUntil==0) Mark(Moment.MovementStarted);
            movingUntil=now+450;
            lastMoved=now;
        }
        else if (movingUntil!=0 && now>=movingUntil)
        {
            Mark(Moment.MovementStopped);
            movingUntil=0;
        }
        if (first || moved || !wasJump) { lastMoved=now; warnedJump=false; }
        if (jumping && !warnedJump && now-lastMoved>1500)
        {
            Mark(Moment.JumpStalled);
            warnedJump=true;
        }
        if (now>=nextTrail && location!=null && (moved || first))
        {
            float speed=lastSample>0 && now>lastSample?1000*travel/(now-lastSample):0;
            Record(new(Moment.Position,area!,Location:location,Speed:float.IsFinite(speed)?MathF.Round(speed,1):null,
                Mounted:mounted,Flying:flying,InCombat:inCombat,Distance:distance,Alias:alias));
            nextTrail=now+500;
        }
        lastSample=now;
        previous=p;
        if (settings.MonitorCombat)
        {
            if (selfCast.Row!=0 && moved) movedWhileCasting=true;
            Cast(player,Participant.Self,now,ref selfCast);
            if (target is IBattleChara victim && selected!=owner) Cast(victim,Participant.Target,now,ref targetCast);
            ObserveEnemies(now,p);
            if (now>=nextStatus) { nextStatus=now+250; Statuses(player); }
        }
    }
}
