using Cozmo.Robot.Vision;
using Cozmo.Transport;
namespace Cozmo.Robot.Manipulation;

// fidelity: M13-033, M13-034, M13-018
// Native dispatch/worker owns the production backend. PlanTo remains an explicit synchronous tool API.
internal sealed class NativeLatticePlannerRuntime : INativePathPlanner,IDisposable
{
    internal readonly object ContextMutex=new();
    private readonly AutoResetEvent _wake=new(false);
    private readonly Thread _worker;
    private readonly LatticePlanner _backend;
    private readonly BlockWorld _world;
    private readonly Func<LatticeCarryingState> _carried;
    private readonly SourceLogSink _source;
    private readonly Action<string> _missing;
    private readonly CozmoEngine? _engine;
    private StateC _start;
    private readonly List<Pose3d> _goals=new(); // impl+C0: own nodes, source parent shared_ptr retained
    private readonly List<(byte Id,StateC C)> _goalContext=new(); // impl+88: admitted RAW pairs, not rounded outputs
    private LatticePlan? _total;
    private int _disposed;
    internal volatile bool F0,F1,F3;
    internal bool F2=>_backend.RunFlag;
    internal bool F4=>true; // Only ctor writes 1; the other goal loop is unreachable.
    internal volatile bool F5;
    private volatile int _status;
    private uint _searchNum;
    private byte _chosenGoal;
    private RetainedSubscription? _runModeSubscription;
    internal event Action<int>? StatusPublished;
    public string Name=>"LatticePlanner";
    public bool SkipsSafetyCheck=>true;
    public int CheckPlanningStatus=>_status;
    internal LatticePlan? TotalPlan=>_total;
    internal LatticePlanner Backend=>_backend;
    // Explicit raw-state constructor for standalone test/tool fixtures.
    internal NativeLatticePlannerRuntime(LatticePlanner backend,BlockWorld world,Func<uint?> carried,SourceLogSink source,Action<string> missing,CozmoEngine? engine=null)
        : this(backend,world,() => LatticeCarryingState.FromRaw(carried()),source,missing,engine) { }
    internal NativeLatticePlannerRuntime(LatticePlanner backend,BlockWorld world,Func<LatticeCarryingState> carried,SourceLogSink source,Action<string> missing,CozmoEngine? engine=null)
    {
        _engine=engine;_backend=backend;_world=world;_carried=carried;_source=source;_missing=missing;
        backend.NativeRuntime=this;backend.SetRunFlag(true);
        _runModeSubscription=engine?.AnimationMessages.SubscribeMessage(0x7B,false,HandleRunMode);
        _worker=new Thread(Worker){IsBackground=true,Name="cozmo-lattice-planner"};_worker.Start();
    }
    private void Publish(int value){_status=value;StatusPublished?.Invoke(value);}
    private void Info(string key,string text)=>_source(EngineLogLevel.Info,"Planner",key,text);
    private void HandleRunMode(object? payload)
    {
        // PlannerRunMode.cs and 0x00736D7C unpack one bool. The handler at
        // 0x005008E4 forwards it to SetIsSynchronous (0x004FFF34..0x004FFF5C).
        if (Volatile.Read(ref _disposed) != 0) return;
        bool synchronous;
        if (payload is bool value) synchronous = value;
        else if (payload is byte[] { Length: 1 } bytes) synchronous = bytes[0] != 0;
        else return;
        F5 = synchronous;
        Info("LatticePlanner.IsSync", synchronous ? "true" : "false");
    }
    public int ComputePath(Pose3d start,IReadOnlyList<Pose3d> goals)
    {
        bool held=Monitor.TryEnter(ContextMutex);
        if(!held)
        {
            if(F0 || F3){_source(EngineLogLevel.Warning,null,"LatticePlanner.ComputePath.AlreadyRunning",$"Tried to compute a new path, but the planner is already running! (timeToPlan {(F0?1:0)}, running {(F3?1:0)})");return 0;}
            Monitor.Enter(ContextMutex);held=true;
        }
        try
        {
            if(F0){_source(EngineLogLevel.Warning,null,"LatticePlanner.ComputePath.PreviousPlanRequested","timeToPlan already set, so another compute path call is already waiting to signal the planner");return 0;}
            AssignGoalPoses(goals); // 0x004FD296..2A4, all full poses before validity/old-context clearing
            _backend.ImportBlockWorldObstaclesWithCarrying(_world,_carried,false); // 0x004FD2B0 precedes old actions/context clearing
            if(_total is {} old)_total=old with{Actions=Array.Empty<MotionPrimitive>(),Penalties=Array.Empty<float>()};
            _goalContext.Clear();
            for(int i=0;i<goals.Count;i++)
            {
                var raw=LatticePlanner.ToStateC(goals[i]); // 0x004FD348..382 reads incoming poses synchronously
                if(_backend.GoalIsValid(raw))_goalContext.Add((unchecked((byte)i),raw));
            }
            if(_goalContext.Count==0)return 0;
            return ComputeNewPathIfNeeded(start,true);
        }
        finally{if(held)Monitor.Exit(ContextMutex);}
    }
    // fidelity: M13-033, M11-084 -- 0x00501BC0/1C40/1C70/1C92/1CA8..BA.
    private void AssignGoalPoses(IReadOnlyList<Pose3d> incoming)
    {
        if(ReferenceEquals(incoming,_goals))return;
        if(incoming.Count>_goals.Capacity)
        {
            ReleaseGoalPoses(); // native deallocates old elements before new storage/copy
            _goals.Capacity=incoming.Count;
        }
        int common=Math.Min(_goals.Count,incoming.Count);
        for(int i=0;i<common;i++)_goals[i].Assign(incoming[i]);
        for(int i=common;i<incoming.Count;i++)_goals.Add(new Pose3d(incoming[i]));
        for(int i=_goals.Count-1;i>=incoming.Count;i--){_goals[i].Dispose();_goals.RemoveAt(i);}
    }
    private void ReleaseGoalPoses()
    {
        for(int i=_goals.Count-1;i>=0;i--)_goals[i].Dispose();
        _goals.Clear();
    }
    public int ComputeNewPathIfNeeded(Pose3d start,bool force)
    {
        if(!Monitor.TryEnter(ContextMutex))return 2;
        try{return StartPlanning(start,force);}finally{Monitor.Exit(ContextMutex);}
    }
    internal int StartPlanning(Pose3d start,bool force)
    {
        if(!Monitor.TryEnter(ContextMutex))
        {
            _source(EngineLogLevel.Error,null,"LatticePlanner.StartPlanning.InternalThreadingError","Somehow failed to get mutex inside StartPlanning, but we should already have it at this point");EngineErrorState.StoreAndMaybeBreak();return 0;
        }
        try
        {
            var stateLog=LatticePlanner.ToStateC(start); // 0x004FEB82..AA, synchronous caller-side snapshot
            var selectedStart=stateLog;
            _backend.SetReplanFlag(force);
            (int Index,float Distance) nearest=(0,float.MaxValue);
            // fidelity: M13-033 force path 0x004FEBD2 -> 0x004FECDA..0x004FECF6: the total takes the zeroed start
            // (0x004FEB6C..0x004FEB7C) and the empty action vector; PlanIsSafe and OldPlanUnsafe are skipped (B-M13-6).
            if(force)_total=new LatticePlan(default,Array.Empty<MotionPrimitive>(),0,0);
            else
            {
                _backend.ImportBlockWorldObstaclesWithCarrying(_world,_carried,true);
                var closest=NativePlanDependencies.FindClosest(_backend.Env.Primitives,_total,stateLog);
                nearest=closest;
                if(closest.Distance>=20f)
                {
                    Info("LatticePlanner.GetPlan.ForcePlan",FormattableString.Invariant($"Current state is {closest.Distance:F6} away from the plan (planIdx {closest.Index}), forcing replan from scratch"));_total=null;
                }
                var retained=_total ?? new LatticePlan(default,Array.Empty<MotionPrimitive>(),0,0);
                var prefix=new LatticePlan(retained.Start,Array.Empty<MotionPrimitive>(),0,0);StateC endpoint=default;
                // StartPlanning calls PlanIsSafe at 0x004FF424 only when force is false.
                if(NativePlanDependencies.PlanIsSafe(retained,nearest.Index,40f,_backend.Env.Primitives,NativeApplyAction,ref prefix,ref endpoint,
                    WriteStandardOutput))return 2;
                Info("LatticePlanner.GetPlan.OldPlanUnsafe",$"old plan unsafe! Will replan, starting from {nearest.Index}, keeping {prefix.Actions.Count} actions from oldPlan.");
                _total=prefix;if(prefix.Actions.Count!=0)selectedStart=endpoint;
            }
            _start=selectedStart; // 0x004FEED6/DA: persist scalar selected start before validation/signal
            _source(EngineLogLevel.Info,"Unnamed","LatticePlanner","currentRobotState:("+LibcxxPrintf.FormatFloat(stateLog.X)+","+LibcxxPrintf.FormatFloat(stateLog.Y)+","+LibcxxPrintf.FormatFloat(stateLog.Theta)+")");
            if(!_backend.CheckContextStart(_start,out _))
            {Info("LatticePlanner.ReplanIfNeeded.InvalidStart","could not set start");return 0;}
            if(!_backend.CheckContextGoalsWithIds(_goalContext,new(),new()))
            {Info("LatticePlanner.ReplanIfNeeded.InvalidGoals","Goals may have moved into collision");return 0;}
            _backend.ImportBlockWorldObstaclesWithCarrying(_world,_carried,false);
            // 0x004FF0C6 prepares the imported obstacles before the search number and run flag change.
            _backend.Env.PrepareForPlanning(key => _source(EngineLogLevel.Error, null, key,
                "../../../../coretech/common/basestation/src/math/fastPolygon2d.cpp:277"));
            // The replanning text (0x004FF08C) and EnvDump (0x004FF272) are diagnostic.
            _searchNum=unchecked(_searchNum+1);Info("LatticePlannerImpl.GetPlan",$"searchNum: {unchecked((int)_searchNum)}");
            _backend.SetRunFlag(true);
            if(!F5){F0=true;Publish(1);_wake.Set();}
            else {Info("LatticePlanner.RunSynchronous.DoPlanning","Do planning now in StartPlanning...");DoPlanning();}
            return 1;
        }
        finally{Monitor.Exit(ContextMutex);}
    }
    internal (LatticeState State,float Penalty) NativeApplyAction(LatticeState state,MotionPrimitive primitive,bool check)=>_backend.Env.ApplyAction(state,primitive.ActionIndex,check,includeVisualCost:false);
    // LatticePlanner slot 0x1C (0x004FF936) forwards to the context's current obstacle buckets.
    // IPathPlanner 0x00509202 discards the safe prefix and returns only the boolean to PathComponent.
    internal bool CheckIsPathSafe(IReadOnlyList<PathSegment> path, float heading)
    {
        lock (ContextMutex)
        {
            // Short planners can ask for safety before any lattice search imported this map.
            if ((_world.Maps.Current?.ReadC2Hazards is not null || _world.Maps.Current?.ReadC2SurfaceBoundary is not null) &&
                !_backend.ImportBlockWorldObstaclesWithCarrying(_world, _carried, true)) return false;
            var environment = _backend.Env;
            if(environment.SurfaceBoundary is {} surface && !surface.AllowsPath(path))return false;
            var primitives = environment.Primitives;
            bool hardLogged=false;
            return NativePlanDependencies.PathIsSafe(path, new List<PathSegment>(), heading, NativePlanDependencies.Describe,
                (segment, geometry, state) =>
                {
                    // Native turns can hit the M1-034 undefined turn-weight
                    // branch. C2 hard cliffs/keep-outs must still reject a
                    // turn whose swept padded footprint intersects them.
                    if(_world.Maps.Current?.ReadC2Hazards is not null && geometry.Kind==3)
                    {
                        float delta=EngineF.RadiansMinus(geometry.End.Theta,state.Theta);
                        int samples=Math.Max(1,(int)Math.Ceiling(Math.Abs(delta)*primitives.InverseAngleStep*2));
                        for(int i=0;i<=samples;i++)if(environment.IsInCollision(state.X,state.Y,state.Theta+delta*i/samples))
                            {
                                environment.LogC2HardCollision("path turn",state with {Theta=state.Theta+delta*i/samples});
                                return (state,LatticeEnvironment.HardPenalty);
                            }
                    }
                    float penalty = NativePlanDependencies.ApplyPathSegment(segment, geometry, ref state, true,
                        EngineF.Bits(0x3727C5AC), primitives.NumAngles, primitives.InverseAngleStep,
                        ContainedPenalties, _source, _missing);
                    return (state, penalty);
                }, _source, WriteStandardOutput);

            IEnumerable<float> ContainedPenalties(int bucket, float x, float y)
            {
                foreach (var (polygon, penalty) in environment.Bucket(bucket))
                    if (!environment.IsC2VisualEdge(polygon) && polygon.Contains(x, y))
                    {
                        if(!hardLogged && penalty>=LatticeEnvironment.HardPenalty)
                        {hardLogged=true;environment.LogC2HardCollision("path sample",bucket,x,y);}
                        yield return penalty;
                    }
            }
        }
    }

    private void DoPlanning()
    {
        using var poseLogs=Pose3d.UseSourceLog(_source,_engine is null?null:_engine.Das.ForceFlushNow);
        Publish(1);
        var result=_backend.DoPlanningContext(_start,_goalContext,out var plan);
        string eventName=result==LatticePlanner.PlanningResult.Failure?"robot.lattice_planner_failure":"robot.lattice_planner_success";
        string eventText=$"{_backend.LastNumExpansions}:{_backend.LastNumConsiderations}";
        if(_engine is {} engine)engine.EmitSourceLog(EngineLogLevel.Event,null,eventName,eventText,new Dictionary<string,string>{{"$data",_backend.LastPlanningElapsedMs.ToString(System.Globalization.CultureInfo.InvariantCulture)}});
        else _source(EngineLogLevel.Event,null,eventName,eventText);
        if(result==LatticePlanner.PlanningResult.Failure){Publish(0);return;}
        if(plan!.Actions.Count==0){Publish(3);return;}
        if(_total is {} prefix && prefix.Actions.Count!=0)
        {
            var end=prefix.States().Last();
            if(end!=plan.Start)
            {
                // 0x005003D0 -> 0x0080D29C -> 0x0080D1BC forwards the string to the DAS error logger.
                _source(EngineLogLevel.Error, null, "LatticePlanner.PlanMismatch",
                    $"trying to append a plan with a mismatching state!\nendState = {FormatState(end)}\nnext plan start = {FormatState(plan.Start)}\n");
                _source(EngineLogLevel.Debug, "Planner", "LatticePlannerImpl", "totalPlan_:");
                PrintPlan(prefix); // 0x0050048E
                _source(EngineLogLevel.Debug, "Planner", "LatticePlannerImpl", "new plan:");
                PrintPlan(plan); // 0x005004D8
                Publish(0); // 0x005004DE, then fall through to the append and final status below.
            }
        }
        _chosenGoal=unchecked((byte)_backend.ChosenGoalId); // 0x005004F0: success-tail snapshot at +0x100.
        var old = _total ?? new LatticePlan(default, Array.Empty<MotionPrimitive>(), 0, 0);
        _source(EngineLogLevel.Debug, "Planner", "LatticePlannerImpl", "old plan");
        PrintPlan(old); // 0x00500532
        _total = NativePlanDependencies.Append(old, plan);
        _source(EngineLogLevel.Debug, "Planner", "LatticePlannerImpl", "new plan");
        PrintPlan(plan); // 0x0050058A reads the backend plan again.
        Publish(2);
    }

    // State stream insertion 0x0084FCBC..0x0084FD16 writes signed x/y and an unsigned heading index.
    private static string FormatState(LatticeState state) => FormattableString.Invariant($"[{state.X},{state.Y},{state.Theta}]");

    private void PrintPlan(LatticePlan plan)
    {
        const string key = "xythetaEnvironment.PrintPlan";
        var state = plan.Start;
        var env = _backend.Env;
        var primitives = env.Primitives;
        _source(EngineLogLevel.Debug, "Unnamed", key, "plan start: " + FormatState(state)); // 0x00855F70..0x00855FAC
        for (int i = 0; i < plan.Actions.Count; i++)
        {
            int action = plan.Actions[i].ActionIndex;
            float x = primitives.ResolutionMm * state.X;
            float y = primitives.ResolutionMm * state.Y;
            float heading = primitives.Angles[state.Theta];
            string name = primitives.Actions[action].Name;
            // 0x00856046..0x008560AA unpacks the current state and prints the stored step penalty.
            _source(EngineLogLevel.Debug, "Unnamed", key,
                FormattableString.Invariant($"{i,2}: ({x:F6}, {y:F6}, {heading:F6} [{state.Theta}]) --> {name} (penalty = {plan.Penalties[i]:F6})"));
            state = env.ApplyAction(state, action, check: false).State; // 0x008560D0..0x008560E2 uses a local StateID.
        }
    }

    private void Worker()
    {
        if (F1) return; // OV09 W1: an exit request observed at thread entry precedes pending work.
        while(true)
        {
            lock(ContextMutex)
            {
                while(!F0 && !F1)
                {
                    Monitor.Exit(ContextMutex);try{_wake.WaitOne();}finally{Monitor.Enter(ContextMutex);}
                }
                if(F0){F3=true;F0=false;try{DoPlanning();}finally{F3=false;}}
            }
            if(F1)return;
        }
    }
    public void StopPlanning(){if(_worker is not null && F3)_backend.SetRunFlag(false);}
    public bool GetCompletePath(Pose3d start,PathMotionProfile profile,out IReadOnlyList<PathSegment> path,out byte goal)
    {
        // Native writes goal after the status 0/1 exits (0x004FFB8C); C# needs the out set first, and Read ignores it on false.
        path=Array.Empty<PathSegment>();goal=_chosenGoal;
        if(_status is 0 or 1 || _total is null)return false;
        var nearest=NativePlanDependencies.FindClosest(_backend.Env.Primitives,_total,LatticePlanner.ToStateC(start));
        Info("LatticePlanner.GetCompletePath.Offset",FormattableString.Invariant($"Robot is {nearest.Distance:F6} from the plan, at index {nearest.Index}"));
        if (nearest.Distance >= 20f)
        {
            // 0x004FFDE4 -> 0x0080D004 emits DAS "%04d %f" with the index and distance.
            _source(EngineLogLevel.Event, null, "LatticePlanner.GetCompletePath.RobotPositionError",
                FormattableString.Invariant($"{nearest.Index:D4} ") + LibcxxPrintf.FormatFixedFloat(nearest.Distance));
            // 0x004FFE0A..0x004FFE2A clears actions before publishing error status.
            _total = _total with { Actions = Array.Empty<MotionPrimitive>(), Penalties = Array.Empty<float>() };
            Publish(0);
            return false;
        }
        _source(EngineLogLevel.Debug,"Planner","LatticePlannerImpl","total path:");
        var raw = new List<PathSegment>();
        NativePlanDependencies.AppendToPath(_backend.Env.Primitives, _total, raw, nearest.Index,
            primitive => primitive.CachedPath, NativePlanDependencies.OffsetStart, _missing, WriteStandardOutput);
        NativePathDiagnostics.PrintPath(raw, WriteStandardOutput); // 0x004FFC76, before replacing final point turns.
        if (Volatile.Read(ref _disposed) != 0) return false; // A host log callback may retire the original planner.
        if (raw.Count != 0)
        {
            // 0x004FFCBA..0x004FFD14: take the endpoint before popping each trailing turn.
            // If the entire path is turns, the first turn's endpoint is retained.
            var endpoint = NativePlanDependencies.GetEndPose(raw[^1]);
            while (raw[^1] is PathSegment.PointTurn)
            {
                raw.RemoveAt(raw.Count - 1);
                if (raw.Count == 0) break;
                endpoint = NativePlanDependencies.GetEndPose(raw[^1]);
            }

            float desired = (float)_goals[_chosenGoal].AngleAroundZ;
            float delta = EngineF.RadiansMinus(desired, endpoint.Theta);
            float speed = delta > 0 ? 2f : -2f;
            Info("LatticePlanner.ReplanIfNeeded.FinalAngleCorrection",FormattableString.Invariant($"LatticePlanner: Final angle off by {delta:F6} rad. DesiredAng = {desired:F6}, endAngle = {endpoint.Theta:F6}, rotSpeed = {speed:F6}. Adding point turn."));
            NativePathBuffer.Append(raw, new PathSegment.PointTurn(endpoint.X, endpoint.Y, desired,
                EngineF.Bits(0x3DB2B8C2), speed, 10, 10, true), WriteStandardOutput, "AppendPointTurn");
        }
        path = NativePathBuffer.ApplyMotionProfile(raw, profile, _source, WriteStandardOutput);
        return true;
    }
    private void WriteStandardOutput(string text)
    {
        if (_engine is { } engine) engine.EmitStackLog(text);
        else StackDiagnostics.Write(text);
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;F1=true;_wake.Set();
        _source(EngineLogLevel.Debug,"Planner","LatticePlanner.DestroyThread.Join","");_worker.Join();
        _source(EngineLogLevel.Debug,"Planner","LatticePlanner.DestroyThread.Joined","");
        ReleaseGoalPoses();_goalContext.Clear(); // 0x00501954 join precedes C0 destruction0x005019D8/DC
        _runModeSubscription?.Dispose();_runModeSubscription=null;_wake.Dispose();_backend.NativeRuntime=null;
    }
}
