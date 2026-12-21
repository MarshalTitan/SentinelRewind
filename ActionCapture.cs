using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace SentinelRewind;

// API 15 delegate signatures come from the installed FFXIVClientStructs.
// Each hook forwards the unchanged arguments exactly once. Hook failures
// leave the sampled game timeline available.
internal sealed unsafe class ActionCapture : IDisposable
{
    private Hook<ActionManager.Delegates.UseAction>? use;
    private Hook<ActionManager.Delegates.UseActionLocation>? ground;
    private Hook<ActionEffectHandler.Delegates.Receive>? receive;
    private readonly ActionBuffer buffer;
    [ThreadStatic] private static int requestDepth;

    public ActionFeed Feed => (use!=null,receive!=null) switch
    {
        (true,true)=>ActionFeed.RequestsAndEffects,
        (true,false)=>ActionFeed.Requests,
        (false,true)=>ActionFeed.Effects,
        _=>ActionFeed.Sampled
    };
    public bool Ground => ground!=null;

    internal ActionCapture(IGameInteropProvider interop,ActionBuffer buffer)
    {
        this.buffer=buffer;
        try
        {
            use=interop.HookFromAddress<ActionManager.Delegates.UseAction>(
                ActionManager.Addresses.UseAction.Value,Use);
            use.Enable();
        }
        catch { Release(ref use); }
        try
        {
            ground=interop.HookFromAddress<ActionManager.Delegates.UseActionLocation>(
                ActionManager.Addresses.UseActionLocation.Value,UseLocation);
            ground.Enable();
        }
        catch { Release(ref ground); }
        try
        {
            receive=interop.HookFromAddress<ActionEffectHandler.Delegates.Receive>(
                ActionEffectHandler.Addresses.Receive.Value,Receive);
            receive.Enable();
        }
        catch { Release(ref receive); }
    }

    private static void Release<T>(ref Hook<T>? hook) where T:Delegate
    {
        try { hook?.Dispose(); } catch { }
        hook=null;
    }

    public void Dispose()
    {
        buffer.Bind(0,0);
        Release(ref receive);
        Release(ref ground);
        Release(ref use);
    }

    private bool Use(ActionManager* manager,ActionType type,uint row,ulong destination,
        uint extra,ActionManager.UseActionMode mode,uint combo,bool* area)
    {
        // UseAction can synchronously call UseActionLocation. Record the
        // outside request once. Queue execution is a separate client step.
        requestDepth++;
        try
        {
            var context=buffer.Capture();
            var before=manager!=null ? manager->LastUsedActionSequence : (ushort)0;
            var tick=Environment.TickCount64;
            bool result=use!.Original(manager,type,row,destination,extra,mode,combo,area);
            if (requestDepth==1 && context.Self!=0 && mode!=ActionManager.UseActionMode.Queue)
                Request(context,type,row,destination,result,false,manager,before,tick);
            return result;
        }
        finally { requestDepth--; }
    }

    private bool UseLocation(ActionManager* manager,ActionType type,uint row,ulong destination,Vector3* point,uint extra,byte flags)
    {
        var context=buffer.Capture();
        var before=manager!=null ? manager->LastUsedActionSequence : (ushort)0;
        var tick=Environment.TickCount64;
        bool result=ground!.Original(manager,type,row,destination,point,extra,flags);
        if (requestDepth==0 && context.Self!=0) Request(context,type,row,destination,result,true,manager,before,tick);
        return result;
    }

    private void Request((uint Self,uint Target,int Epoch,string? Alias) context,ActionType type,
        uint row,ulong destination,bool accepted,bool location,ActionManager* manager,ushort before,long tick)
    {
        try
        {
            if (type is not (ActionType.Action or ActionType.CraftAction or ActionType.PvPAction or ActionType.Item)) return;
            var sequence=accepted && manager!=null && manager->LastUsedActionSequence!=before
                ? manager->LastUsedActionSequence : (ushort)0;
            var aim=ActionBuffer.Destination((uint)destination,context.Self,context.Target);
            if (location && aim==Aim.None) aim=Aim.Ground;
            buffer.Push(new(DateTime.UtcNow,accepted?Moment.RequestAccepted:Moment.RequestRejected,
                Participant.Self,aim,(byte)type,row,Alias:aim==Aim.CurrentTarget?context.Alias:null,Sequence:sequence,Tick:tick),context.Epoch);
        }
        catch { /* Diagnostics cannot affect the client result. */ }
    }

    private void Receive(uint source,Character* actor,Vector3* point,ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects,GameObjectId* targets)
    {
        try
        {
            var context=buffer.Capture();
            if (context.Self!=0 && header!=null && (header->NumTargets==0 || targets!=null && effects!=null) &&
                header->NumTargets<=32 && header->ActionId!=0)
            {
                var role=ActionBuffer.Role(source,context.Self,context.Target);
                if (role!=Participant.None)
                {
                    int n=header->NumTargets;
                    var summary=new EffectTotals();
                    EffectTotals? received=null;
                    var aim=Aim.None;
                    for (int i=0;i<n;i++)
                    {
                        uint target=targets[i].ObjectId;
                        // Bystanders contribute only their direct effects on us.
                        if (role==Participant.Other && target!=context.Self) continue;
                        if (i==0 || target==context.Self || role==Participant.Self && target==context.Target)
                            aim=ActionBuffer.Destination(target,context.Self,context.Target);
                        summary=summary with {Targets=summary.Targets+1};
                        if (target==context.Self) received=new EffectTotals(1,0,0,0,0);
                        foreach (ref readonly var effect in effects[i].Effects)
                        {
                            if (effect.Type==0) break;
                            summary=summary.Add(effect.Type,effect.Value,effect.Param3,effect.Param4);
                            if (target==context.Self) received=received?.Add(effect.Type,effect.Value,effect.Param3,effect.Param4);
                        }
                    }
                    if (summary.Targets>0 || n==0 && role!=Participant.Other)
                        buffer.Push(new(DateTime.UtcNow,Moment.ActionEffect,role,aim,header->ActionType,
                            header->ActionId,summary,role==Participant.Target || aim==Aim.CurrentTarget?context.Alias:null,
                            received,header->SourceSequence,Environment.TickCount64),context.Epoch);
                }
            }
        }
        catch { /* Skip invalid observations. */ }
        receive!.Original(source,actor,point,header,effects,targets);
    }
}
