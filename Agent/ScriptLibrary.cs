using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraBlind;

public sealed class ScriptLibrary
{
    static readonly object gate = new();
    readonly string directory;
    public ScriptLibrary(string directory) => this.directory = directory;
    internal static string FunctionSource(string code) => "(function(input) {\n" + code + "\n});";
    static readonly string[] Templates = { "navigate_observe", "collect_detour", "passing_chest", "passing_plant", "use_life_crystals", "sample_tile_variants", "observe_boss_control", "recover_pressure_plate", "recover_navigation", "safety_reactions", "combat_approach", "combat_loadout", "inventory_space", "gather_route", "hunt_drops", "reactive_travel", "task_reactions", "decision_travel", "decision_reactions", "joint_reactions", "joint_combat", "build_combat_enclosure", "tactical_reactions", "travel_maneuver", "travel_intent", "resource_intents", "craft_batch", "restock_ammo", "feedback_combat", "build_block_pattern", "travel_disarm_plates", "early_exploration_route", "ensure_town_housing", "invasion_response", "minecart_travel", "grapple_move", "bank_coins", "pack_workstations", "climb_existing_rope", "opportunity_decision" };
    static readonly string[] BuiltIns = { "recover_navigation", "inventory_space", "travel_intent", "joint_combat", "build_combat_enclosure", "safety_reactions", "passing_chest", "passing_plant", "task_reactions", "combat_approach", "combat_loadout", "verify_boss_arena", "gather_route", "hunt_drops", "use_life_crystals", "resource_intents", "craft_batch", "restock_ammo", "feedback_combat", "build_block_pattern", "travel_disarm_plates", "early_exploration_route", "ensure_town_housing", "invasion_response", "minecart_travel", "grapple_move", "bank_coins", "pack_workstations", "climb_existing_rope", "opportunity_decision", "review_goal_progress", "learned_follow_travel" };
    internal static string BuiltinIndex => string.Join("\n", BuiltIns.Select(name =>
        name + "@0: " + Example(name)["detail"].ToString().Split('。')[0]));

    static JsonObject Template(string name, string detail, string code) => new()
    {
        ["name"] = name, ["found"] = true, ["revision"] = 0, ["template"] = true,
        ["callable"] = BuiltIns.Contains(name),
        ["validation"] = "example_not_live_verified", ["detail"] = detail, ["code"] = code
    };

    public static JsonObject Example(string name)
    {
        if (name == "verify_boss_arena") return Template(name,
            "实走验证所选战斗路线并登记战斗边界。input.region为世界格{x,y,width,height}，route为至少两个已观察的stand落脚点{x,y}，当前须在范围内。沿原路往返，发现身体出界或碰液体即返回实证。可传tactics说明打法。仅ready后在同一脚本继续召唤；需要试跳或额外入场路线时由脚本另行验证。",
            """
            const {region,route,tactics}=input;
            const integer = Number.isInteger;
            if(!region||!['x','y','width','height'].every(k=>integer(region[k]))||region.x<0||region.y<0||region.width<1||region.height<1
                ||!Array.isArray(route)||route.length<2||route.some(p=>!p||!integer(p.x)||!integer(p.y)))
              throw new Error('verify_boss_arena needs a region and two or more stand points');
            if(!route.some(p=>p.x!==route[0].x||p.y!==route[0].y)) throw new Error('Arena route needs distinct stand points');
            if(route.some(p=>p.x<region.x||p.y<region.y||p.x>=region.x+region.width||p.y>=region.y+region.height))
              throw new Error('Arena stand points must be inside the proposed region');
            const match=rule=>rule.kind==='confine'&&rule.scope==='task'&&rule.behaviors.length===1&&rule.behaviors[0]==='dodge'
              &&['x','y','width','height'].every(k=>rule.region?.[k]===region[k]);
            const rules=tool('control',{operation:'status'}).overrides?.rules??[];
            const conflicts=rules.filter(r=>r.kind==='confine'&&r.behaviors.includes('dodge')&&!match(r));
            if(conflicts.length)return {status:'needs_preparation',reason:'existing_dodge_region',rules:conflicts.map(r=>r.id)};
            const verified=[];
            let unsafe=null;
            const check=()=>{
              const p=tool('get_state',{fields:['player']}).player;
              if(!p||p.dead) unsafe={reason:'player_unavailable'};
              else if(p.in_liquid) unsafe={reason:'entered_liquid',pos:p.pos};
              else if(p.pos.x<region.x*16||p.pos.y<region.y*16||p.pos.x+p.width>(region.x+region.width)*16
                  ||p.pos.y+p.height>(region.y+region.height)*16) unsafe={reason:'outside_region',pos:p.pos};
              return unsafe!==null;
            };
            for(const point of [...route,...route.slice(0,-1).reverse()]){
              const result=navigate_until({...point,mode:'stand',open_only:true},check);
              if(unsafe||!result.done||!result.arrival?.at_requested_stand)
                return {status:'needs_preparation',point,verified,...(unsafe??{reason:result.error??result.reason??'stance_not_reached'}),
                  arrival:result.arrival};
              if(check())return {status:'needs_preparation',point,verified,...unsafe};
              verified.push(result.arrival.target);
            }
            if(tactics){
              const receipt=tool('set_combat',{boss_tactics:tactics});
              if(receipt.error)return {status:'needs_preparation',reason:receipt.error,verified};
            }
            const existing=rules.find(match);
            const receipt=existing?null:tool('control',{operation:'confine',behaviors:['dodge'],scope:'task',region,reason:'Verified boss movement route'});
            const rule=existing??receipt?.overrides?.rules?.find(r=>r.id===receipt.id&&match(r));
            return rule?{status:'ready',region,verified,rule:rule.id}
              :{status:'needs_preparation',reason:receipt?.error??'dodge_region_unconfirmed',verified};
            """);
        if (name == "learned_follow_travel") return Template(name,
            "Consider a saved movement skill during follow navigation and keep following while the decision is pending.",
            """
            const {skills,instruction}=input;
            const moves=skills.filter(s=>s.effect==='motion').map(s=>{
              const {demonstration,...latest}=s.motion;
              return demonstration?{...s,motion:demonstration,latest}:s;
            });
            const trackSkill=skills.find(s=>s.effect==='rail_boost');
            let lastMove=null,reviewed=null,walking=null,lastApplied=null,pending=null;
            const dismiss=outcome=>{
              if(!pending)return;
              print({decision:'follow_motion',request:pending.decision.request_id,applied:false,outcome,until:pending.until});
              pending=null;
            };
            const readiness=p=>[p.on_ground?1:0,p.dash?.active?-1:p.dash?.cooldown_ticks>0?1:0].join(':');
            const memory=args=>input.remember?tool('__follow_experience',args):{};
            const outcomes={};
            const observedReach={};
            const gap=t=>Math.hypot(t.dx,t.dy??0);
            const estimate=(t,vx,m)=>{
              const project=x=>{
                const move=Math.round(x-m.dx),remaining=x-vx*m.frames;
                const follow=remaining*t.dx<=0?0:Math.round(remaining);
                return {move,follow,gain:Math.abs(follow)-Math.abs(move)};
              };
              const braking=t.vy===0&&t.input_x===0&&t.vx!==0;
              const coasting=project(t.dx+t.vx*m.frames);
              const release=ticks=>{
                const stop=t.observed_braking;
                const fraction=stop?.ticks>0?Math.min(1,(m.frames-ticks)/stop.ticks):0;
                const slide=fraction?Math.round(stop.dx*fraction*(2-fraction)):0;
                return {...project(t.dx+t.vx*ticks+slide),slide_px:slide||undefined};
              };
              const stopped=release(0);
              const run=t.horizontal_run;
              const remaining=run?.past?.map(r=>r[1]-run.held_ticks).filter(n=>n>=0).sort((a,b)=>a-b);
              if(remaining?.length&&t.vx*t.input_x>0){
                const mid=Math.floor(remaining.length/2);
                const ticks=remaining.length%2?remaining[mid]:Math.round((remaining[mid-1]+remaining[mid])/2);
                if(ticks<m.frames)return {frames:m.frames,now:coasting,if_stops:stopped,
                  if_repeat_hold:{ticks,samples:remaining.length,...release(ticks)}};
              }
              return braking?{frames:m.frames,now:stopped,if_coasts:coasting}
                :{frames:m.frames,now:coasting,if_stops:t.vx?stopped:undefined};
            };
            const launchOptions=(motion,launch)=>{
              if(!launch?.same_profile)return {demonstration:motion};
              const trip=launch?.trip;
              const full=Number.isFinite(trip?.travel_px?.dx)&&trip.total_ticks>0
                ?{...trip.travel_px,frames:trip.total_ticks}:null;
              return {full_trip:full,closest_launch:launch.motion?.frames>0?launch.motion:null,
                demonstration:full?null:motion};
            };
            const measure=(start,end,dx,dy,frames)=>({
              frames,travel_px:{dx:Math.round(dx),dy:Math.round(dy)},
              gap_before_px:Math.round(gap(start)),gap_after_px:end?.id===start.id?Math.round(gap(end)):null,
              progress_px:Math.round(gap(start)-Math.hypot(start.dx-dx,(start.dy??0)-dy))
            });
            const considerMove=(teammate,direction)=>{
              const criteria={follow:'Stay on the current route.'}, options={};
              for(const [i,m] of moves.entries()){
                if(!m||Math.sign(m.motion.dx)!==direction)continue;
                const id='move_'+i;
                options[id]=m;
                criteria[id]=m.name+' '+m.usage+' '+JSON.stringify(m.motion);
              }
              if(!Object.keys(options).length){walking=null;return;}
              const radius=8;
              const extent=observedReach[direction]??={x:radius,y:radius};
              const include=m=>{
                if(!m)return;
                extent.x=Math.max(extent.x,Math.ceil(Math.abs(m.dx)/16)+1);
                extent.y=Math.max(extent.y,Math.ceil(Math.abs(m.dy??0)/16)+2);
              };
              for(const m of Object.values(options)){include(m.motion);include(m.latest);}
              const scene=tool('combat_assess',{radius,terrain_radius:Math.min(12,extent.y),terrain_reach_x:direction*extent.x,movement_loadout:true});
              if('teammate' in scene){
                if(scene.teammate?.id!==teammate.id||scene.teammate.within_follow_range||Math.sign(scene.teammate.dx)!==direction){
                  dismiss(scene.teammate?.within_follow_range?'arrived':'leader_changed');
                  walking=null;return;
                }
                teammate=scene.teammate;
              }
              const context=[teammate.id,teammate.trace_revision,direction,lastApplied,teammate.input_x].join(':');
              if(pending&&pending.context!==context)dismiss('leader_changed');
              const {near_body_tiles,...terrain}=scene.terrain;
              const hazards=[scene.targets.length,scene.projectiles.length,scene.player.hp,
                terrain.trap_tiles.length,terrain.contact_damage_tiles.length,terrain.unstable_tiles.length].join(':');
              const risk=hazards+':'+readiness(scene.player);
              if(pending&&terrain.tick>pending.until)dismiss('expired');
              if(pending&&hazards!==pending.hazards)dismiss('hazards_changed');
              if(pending&&readiness(scene.player)===pending.guard)return;
              if(reviewed?.context===context&&reviewed.risk===risk
                &&Math.abs(terrain.origin.x-reviewed.x)<radius&&Math.abs(terrain.origin.y-reviewed.y)<radius
                &&terrain.tick-reviewed.tick<60)return;
              const {player}=scene;
              const aheadOf=map=>{
                const foot=map.player_bounds;
                return foot?map.rows.slice(foot.bottom-map.origin.y-2,foot.bottom-map.origin.y+4)
                  .map(row=>(direction>0?row.slice(foot.right-map.origin.x+1):row.slice(0,foot.left-map.origin.x).split('').reverse().join('')).slice(0,radius)):[];
              };
              const ahead=aheadOf(terrain);
              const describe=(p,t,v)=>({ahead,direction,ground:p.on_ground,vx:v?.x*direction,vy:v?.y,
                leader_vx:t.vx*direction,leader_input:t.input_x*direction,leader_dy:t.dy,gap_px:Math.round(gap(t))});
              const finish=(start,end,dx)=>({
                gap_forward_px:Math.round(end.dx*direction),gap_down_px:Math.round(end.dy??0),
                leader_forward_px:Math.round((dx+end.dx-start.dx)*direction),
                leader_input:end.input_x*direction
              });
              const entry=describe(player,teammate,player.velocity);
              const samples=[];
              let currentRoute=null;
              if(walking&&(walking.context!==context||walking.leader.trace_revision!==teammate.trace_revision||!player.pos))walking=null;
              if(walking){
                const frames=terrain.tick-walking.tick;
                if(frames>0){
                  const trip={entry:walking.entry,
                    ...measure(walking.leader,teammate,player.pos.x-walking.pos.x,player.pos.y-walking.pos.y,frames),
                    hp_change:player.hp-walking.hp};
                  currentRoute={frames,approach:Math.round(100*trip.progress_px/frames)/100,
                    closing:Math.round(100*(trip.gap_before_px-trip.gap_after_px)/frames)/100};
                  if(frames>=walking.window){
                    samples.push(trip);
                    walking=null;
                  }
                }
              }
              if(!walking&&player.pos){
                const durations=Object.values(options).map(m=>m.motion.frames).filter(n=>n>0).sort((a,b)=>a-b);
                walking={context,tick:terrain.tick,leader:teammate,entry,pos:player.pos,hp:player.hp,
                  window:durations[Math.floor(durations.length/2)]??1};
              }
              const variant=m=>[m.hash,m.motion.args];
              const experience=memory({entry,samples,variants:Object.fromEntries(Object.entries(options).map(([id,m])=>[id,variant(m)]))});
              const pace=experience.follow?.forward_px_per_tick??experience.follow?.estimated_forward_px_per_tick;
              const baseline=Number.isFinite(experience.follow?.forward_px_per_tick)?'measured follow':
                Number.isFinite(pace)?'similar trips, different terrain; check obstacles':'instantaneous velocity';
              const followVx=p=>Number.isFinite(pace)&&p.on_ground===entry.ground?direction*pace:(p.vel??p.velocity).x;
              const comparison=pending?{}:Object.fromEntries(Object.entries(options).filter(([,m])=>
                Number.isFinite(teammate.vx)&&Number.isFinite(player.velocity?.x)&&m.motion.frames>0).map(([id,{motion}])=>{
                const compare=m=>{
                  include(m);
                  const x=player.pos.x+m.dx,y=player.pos.y+(m.dy??0);
                  return {...estimate(teammate,followVx(player),m),
                    beyond_map:x<terrain.origin.x*16||x+player.size_pixels.width>(terrain.origin.x+terrain.rows[0].length)*16
                      ||y<terrain.origin.y*16||y+player.size_pixels.height>(terrain.origin.y+terrain.rows.length)*16};
                };
                const launch=launchOptions(motion,experience[id]?.closest_launch_terrain);
                const after_landing=experience[id]?.after_landing?.map(r=>{
                  const measured=r.travel_px?{...r.travel_px,frames:r.total_ticks}:{dx:r.dx,dy:r.dy,frames:r.move_ticks};
                  return measured.frames>0&&Number.isFinite(measured.dx)
                    ?{...compare(measured),includes_handoff:!!r.travel_px}:null;
                });
                return [id,{...Object.fromEntries(Object.entries(launch).filter(([,v])=>v).map(([k,v])=>[k,compare(v)])),after_landing}];
              }));
              const retry=pending;
              pending=null;
              const decision=retry?.decision??tool('jev_judge',{channel:'follow_motion',context,
                state:{instruction,teammate,player:scene.player,terrain,fall:scene.fall_forecast,experience,current_route:currentRoute,
                  horizontal_estimate:{baseline,assumes:'Signed horizontal gaps in px. Follow brakes on reaching the leader. Now assumes grounded release without input, otherwise keeps velocity. if_stops means release now. Release estimates use slide_px from the last ground stop with uniform deceleration, less reliable in air. Positive gain ends closer than following over equal time. Prefer full_trip on matching terrain; closest_launch and demonstration exclude overhead. Weigh gains against prior_dx_error_px for the corresponding forecast source; never apply demonstration error to a measured trip. Airborne? Choose for the next landing. after_landing assumes the gap persists. Navigation continues and launch is rechecked.',comparison},
                  last_use:Object.fromEntries(Object.keys(options).filter(k=>outcomes[k]).map(k=>[k,outcomes[k]])),
                  threats:scene.targets.map(t=>({x:t.x,y:t.y,damage:t.contact_damage})),projectiles:scene.projectiles},
                questions:{movement:{type:'choice',criteria,
                  instructions:'Catch up quickly and safely. Compare projected gaps over equal time. Use teammate.horizontal_run and recent holds to weigh continued travel against stopping during the move. if_repeat_hold projects stopping after the median remaining ticks of past holds lasting at least this long. Weigh repeated patterns, not a fixed schedule. Closing measures actual gap reduction. Negative approach can still be good if the leader moved. In finish, negative gap_forward_px means the bot ended ahead along the original chase axis. Compare leader_forward_px and final input to distinguish a turn from overshooting a stationary leader. Prefer comparable full trips over demonstrations. same_profile matches terrain transitions, not obstacle distances. Check whether past obstacles exist here before transferring results. A climb can help despite little horizontal gain. Check the live route and landing. Try an untested move when the projected advantage is clear. Keep steering for hazards, marginal or conflicting evidence, or overshoot.'}}});
              if(decision.in_flight)reviewed=null;
              if(decision.status!=='ready'||(!retry&&decision.request_id===lastMove))return;
              lastMove=decision.request_id;
              const choice=decision.result?.answers?.movement?.choice;
              const m=options[choice];
              const settled=decision.in_flight?null:{context,risk,...terrain.origin,tick:terrain.tick};
              if(!m){reviewed=settled;return;}
              reviewed=null;
              const before=retry&&scene.teammate?{snapshot_tick:terrain.tick,teammate:scene.teammate,
                player:{...player,vel:player.velocity}}:tool('get_state',{fields:['teammate','player']});
              if(before.teammate?.id!==teammate.id||before.teammate.trace_revision!==teammate.trace_revision||before.teammate.within_follow_range
                  ||before.teammate.input_x!==teammate.input_x||Math.sign(before.teammate.dx)!==direction||before.player.dead)return;
              const forecasts=launchOptions(m.motion,experience[choice]?.closest_launch_terrain);
              if(Number.isFinite(before.teammate.vx)&&Number.isFinite(before.player.vel?.x)&&m.motion.frames>0){
                const checks=Object.values(forecasts).filter(a=>a?.frames>0).map(a=>estimate(before.teammate,followVx(before.player),a));
                const stationary=before.teammate.input_x===0&&before.teammate.vx===0&&before.teammate.vy===0;
                if(checks.every(c=>direction*c.now.move<0&&(stationary||c.now.gain<0))){
                  print({decision:'follow_motion',request:lastMove,skill:m.name,applied:false,outcome:'overshoot',checks});
                  return;
                }
              }
              walking=null;
              const {act,value,entry:guard,notStarted}=skill(m.name,m.revision,m.motion.args,m.name,m.hash);
              if(!retry&&!act&&value?.ready===false&&guard&&m.motion.frames>0)
                pending={decision,guard:readiness(guard),context,hazards,airborne:guard.on_ground===false,
                  window:m.motion.frames,until:(guard.tick??terrain.tick)+m.motion.frames};
              const dx=act?.motion_delta?.dx??0;
              const timedOut=act?.outcome==='timeout'&&act.frames>0&&!!act.motion_delta;
              const completed=act?.outcome==='done'&&Math.sign(dx)===direction&&!value?.error;
              const checkFailed=completed&&(value?.ok===false||value?.done===false);
              const applied=completed&&!checkFailed;
              const interrupted=act?.outcome==='follow_interrupted';
              let measured=null;
              if(!act||notStarted||(interrupted&&!act.motion_delta))
                reviewed=pending?null:settled;
              else if(!completed&&!timedOut&&!interrupted)moves[moves.indexOf(m)]=null;
              else {
                lastApplied=lastMove;
                const after=tool('get_state',{fields:['teammate','player']});
                const start=before.teammate,dy=act.motion_delta.dy;
                measured={dx,dy,frames:act.frames,skill_check_failed:checkFailed||undefined,timeout:timedOut,unmet:act.unmet_condition,entry_velocity:act.motion_delta.entry_velocity,
                  leader_at_launch:act.motion_delta.leader_at_launch,
                  exit_velocity:act.player?.vel,apex:act.observation?.apex,
                  ...measure(start,after.teammate,dx,dy,act.frames),
                  hp_change:after.player.hp-before.player.hp};
                if(after.teammate?.id===start.id&&after.teammate.trace_revision===start.trace_revision&&!after.player.dead
                    &&after.snapshot_tick>before.snapshot_tick){
                  const elapsed=after.snapshot_tick-before.snapshot_tick;
                  const travelX=after.player.pos.x-before.player.pos.x;
                  const result=measure(start,after.teammate,travelX,after.player.pos.y-before.player.pos.y,elapsed);
                  result.finish=finish(start,after.teammate,travelX);
                  if(!interrupted)result.launch_prediction=Object.fromEntries(Object.entries(forecasts)
                    .filter(([,f])=>f?.frames>0&&Number.isFinite(f.dx))
                    .map(([source,f])=>[source,{dx:f.dx,frames:f.frames,
                      abs_error_px:Math.round(Math.abs((source==='full_trip'?travelX:dx)-f.dx))}]));
                  memory({samples:[{variant:variant(m),entry:describe(before.player,start,before.player.vel),
                    launch_ahead:act.entry_terrain?aheadOf(act.entry_terrain):ahead,
                    actual_move:{dx:Math.round(dx),dy:Math.round(dy),frames:act.frames,entry_velocity:act.motion_delta.entry_velocity,
                      leader_at_launch:act.motion_delta.leader_at_launch,
                      skill_check_failed:checkFailed||undefined,interrupted:interrupted||undefined,timeout:timedOut||undefined,unmet:act.unmet_condition},
                    ...result,hp_change:measured.hp_change}]});
                  measured.trip=result;
                  include(result.travel_px);
                }
                if(!interrupted)outcomes[choice]=measured;
              }
              print({decision:'follow_motion',request:lastMove,skill:m.name,dx,applied,
                deferred:!!pending,rechecked:!!retry,guard:act?undefined:guard,
                measured,
                outcome:act?.outcome??act?.error??value?.error??'not_started'});
            };
            let lastRun=null,tried=null,lastRequest=null;
            const sameRun=(a,b)=>a?.y===b.y&&a?.direction===b.direction
              &&a?.run_start_x===b.run_start_x&&a?.run_end_x===b.run_end_x;
            on('tick',event=>{
              const destination=event.execution?.args;
              const keepFollowing={handled:true};
              if(event.execution?.tool!=='nav_to'||!destination?.follow_teammate){
                dismiss('follow_ended');
                lastRun=tried=walking=null;
                return keepFollowing;
              }
              const movement=trackSkill?tool('combat_assess',{radius:8,fields:['follow_travel']}).follow_travel:null;
              const teammate=trackSkill?movement?.teammate:event.motion_leader??tool('get_state',{fields:['teammate']}).teammate;
              if(!teammate||teammate.within_follow_range){
                dismiss(teammate?'arrived':'leader_changed');
                lastRun=tried=reviewed=walking=null;return keepFollowing;
              }
              const direction=Math.sign(teammate.dx);
              if(pending&&event.motion_revised){
                dismiss('movement_choice_revised');
                return keepFollowing;
              }
              if(!trackSkill&&pending&&event.motion_unchanged_tick<=pending.until
                  &&pending.context===[teammate.id,teammate.trace_revision,direction,lastApplied,teammate.input_x].join(':')){
                if(pending.airborne)pending.until=Math.max(pending.until,event.motion_unchanged_tick+pending.window);
                return {handled:true,await_motion_change:pending.guard,motion_until:pending.until};
              }
              if(!trackSkill){considerMove(teammate,direction);return {handled:true,await_motion_change:pending?.guard,motion_until:pending?.until};}
              const rails=movement.rail_boost_targets?.filter(r=>r.direction===direction)??[];
              const first=rails.find(candidate=>sameRun(lastRun,candidate))??rails[0];
              const rail=first&&rails.filter(candidate=>sameRun(first,candidate)).at(-1);
              lastRun=rail??null;
              if(!rail){tried=null;considerMove(teammate,direction);return {handled:true,await_motion_change:pending?.guard,motion_until:pending?.until};}
              dismiss('rail_available');
              walking=null;
              const context=[teammate.id,rail.y,rail.run_start_x,rail.run_end_x,direction,trackSkill.name,trackSkill.revision].join(':');
              if(context===tried)return keepFollowing;
              const {x,y}=rail;
              const ride=movement.rail_routes?.find(r=>r.direction===direction&&r.y===y
                &&r.x>=rail.run_start_x&&r.x<=rail.run_end_x&&r.ride_tiles*16<Math.abs(teammate.dx));
              const single=r=>r&&r.run_start_x===r.x&&r.run_end_x===r.x;
              const intent=single(rail)?[teammate.id,direction,trackSkill.name,trackSkill.revision,
                !!movement.targets?.length,!!movement.projectiles?.length,!!movement.fall_forecast?.lethal].join(':'):context;
              const decision=tool('jev_judge',{channel:'learned_follow',context:intent,interval_ms:500,max_age_ms:1500,
                state:{instruction,teammate,destination,player:movement.player,running:movement.running,rail,ride:ride??null,measured_boost:trackSkill.measured_boost,
                  recent_arrivals:movement.recent_arrivals,
                  fall_forecast:movement.fall_forecast,targets:movement.targets,projectiles:movement.projectiles},
                questions:{movement:{type:'choice',
                  instructions:'Minimize time to stop within interaction range (x,y tiles, 16 pixels per tile). The bot keeps running during this decision. Compare closing time using teammate velocity, run acceleration and speed limits versus measured launch speed in pixels per tick (boost magnitude applies in either direction). Compare recent stop_ticks only for similar gaps and leader movement in pixels. Allow for braking, overshooting and hazards. A ride requires mounting, accelerating and dismounting. Respect explicit practice requests when safe.',
                  criteria:{follow:'Walk if the requested maneuver is unsafe, or if walking is preferable and no maneuver was requested.',ride:'Only if ride is present, ride its short stretch then dismount.',skill:'Preferred when the teammate asks for boosts. Accelerate in the current direction using the live reachable anchor ahead, then continue following.'}}}});
              const previous=decision.input_state?.rail;
              const equivalent=single(rail)&&single(previous)&&previous.direction===direction
                &&decision.input_state.teammate?.id===teammate.id;
              if(decision.status!=='ready'||decision.request_id===lastRequest
                  ||!(sameRun(previous,rail)||equivalent))return keepFollowing;
              lastRequest=decision.request_id;
              const choice=decision.result?.answers?.movement?.choice;
              print({decision:'learned_follow',skill:trackSkill.name,choice,anchor:{x,y},gap_tiles:teammate.dx/16});
              if(choice!=='skill'&&!(choice==='ride'&&ride&&decision.input_state.ride))return keepFollowing;
              tried=context;
              const receipt=choice==='ride'?skill('minecart_travel',0,ride):skill(trackSkill.name,trackSkill.revision,{x,y});
              print({decision:'learned_follow',skill:trackSkill.name,receipt});
              return {...keepFollowing,outcome:receipt?.outcome??receipt?.error};
            },{append:true});
            return {};
            """);
        if (name == "climb_existing_rope") return Template(name,
            "从相邻列抓住已存在的绳索并爬升，按实际抓绳和位移验收。传入x和tiles，可指定tile_name。Align with an existing rope, verify the latch and climb.",
            """
            const {x,tiles,tile_name='Rope'}=input??{};
            if(!Number.isInteger(x)||!Number.isInteger(tiles)||tiles<1||tiles>12)
              return {error:'invalid_rope_target'};
            const p=tool('combat_assess',{fields:['player']}).player;
            const column=Math.floor((p.pos.x+p.size_pixels.width/2)/16);
            const head=Math.floor((p.pos.y-8)/16);
            if(Math.abs(x-column)>1) return {error:'rope_requires_approach',x,head};
            const source=tool('find_tiles',{name:tile_name,n:1,source_area:{x,y:head,width:1,height:1}});
            if(source.error||!source.tiles?.some(t=>t.x===x&&t.y===head))
              return {error:source.error??'rope_contact_tile_missing',x,head};
            const steps=[];
            if(x!==column)steps.push({keys:[x<column?'left':'right'],until:{moved:{dx:x-column}}});
            steps.push({keys:['up'],until:{frames:2}});
            const grip=tool('act',{steps,timeout_frames:90});
            if(!grip.player?.on_rope)return {outcome:'no_progress',reason:'rope_latch_not_observed',player:grip.player};
            const start=grip.player.origin_cell[1];
            const climb=tool('act',{steps:[{keys:['up'],until:{moved:{dy:-tiles}},invariant:{on_rope:true}}],timeout_frames:180});
            const climbed=start-(climb.player?.origin_cell?.[1]??start);
            return {outcome:climb.outcome==='done'&&climbed>=tiles?'done':'no_progress',climbed,player:climb.player};
            """);
        if (name == "pack_workstations") return Template(name,
            "收回自己临时放置的制作站。传入stations:[{item_type,tile_name,placement}]，placement为原place_at回执。离开前核验实际拾取。Reclaim verified temporary workstations before leaving.",
            """
            const stations=input?.stations;
            if(!Array.isArray(stations)||stations.length===0)return {error:'missing_workstation_placements'};
            const recovered=[];
            for(const {item_type,tile_name,placement} of stations){
              const cell=placement?.cells?.[0],at=cell?.world;
              if(placement?.placed!==1||cell?.verified!==true||!Array.isArray(at)||at.length!==2
                ||!at.every(Number.isInteger)||!Number.isInteger(item_type)||item_type<=0||!tile_name)
                return {error:'workstation_placement_unverified',recovered};
              if(cell.cells?.[0]?.result!=='placed'){
                const item=tool('game_catalog',{kind:'item',name:String(item_type)}).matches?.find(m=>m.type===item_type);
                if(!item?.places_tile?.names?.some(n=>n.internal===tile_name)
                  ||!item.display_names?.some(name=>placement.lost?.[name]===1))
                  return {error:'workstation_placement_unverified',recovered};
              }
              const [x,y]=at;
              const inventory=()=>tool('get_state',{fields:['inventory_counts']}).inventory_counts[item_type]??0;
              const area={x,y,width:1,height:1};
              const observe=()=>tool('find_tiles',{name:tile_name,n:1,source_area:area});
              const source=observe();
              if(source.error||!source.tiles?.some(tile=>tile.x===x&&tile.y===y))
                return {error:source.error??'workstation_source_changed',x,y,item_type,recovered};
              const before=inventory();
              let result=tool('gather',{targets:[{item_type,count:before+1,tile_names:[tile_name]}],
                source_area:area});
              let count=inventory()-before;
              const after=observe();
              if(count<1&&!after.error&&after.tiles?.length===0){
                result=tool('gather',{targets:[{item_type,count:before+1}],
                  source_area:{x:Math.max(0,x-4),y:Math.max(0,y-4),width:9,height:9}});
                count=inventory()-before;
              }
              if(count<1||after.error||after.tiles?.length!==0)
                return {error:result.error??after.error??'workstation_pickup_unverified',outcome:result.outcome,x,y,item_type,recovered};
              recovered.push({item_type,x,y,count});
            }
            return {ok:true,recovered};
            """);
        if (name == "bank_coins") return Template(name,
            "就地用小猪存钱罐快速堆叠钱币与可合堆物品。传x/y交互已放好的存钱罐，带place:true可在指定的可达家具或平台上临时放好，存钱后收回。Quick-stack into a Piggy Bank, verify the coins and reclaim a temporarily placed bank.",
            """
            const coins=()=>tool('get_state',{fields:['player']}).player.coins;
            const readBank=()=>tool('slot_state',{section:'container',slot:0});
            const before=coins();
            if(before===0)return {ok:true,outcome:'no_carried_coins',banked_copper:0};
            const {x,y}=input??{};
            let reclaim=0;
            const finish=result=>{
              if(!reclaim)return result;
              if(readBank().container===-2)tool('interact',{x,y});
              const picked=tool('gather',{targets:[{item_type:87,count:reclaim,tile_names:['PiggyBank']}],
                source_area:{x:x-1,y,width:3,height:1}});
              return {...result,ok:result.ok===true&&picked.outcome==='enough',
                portable_bank_recovered:picked.outcome==='enough',recovery_error:picked.error??picked.reason??null};
            };
            let bank=readBank();
            if(bank.cursor?.type>0)return {error:'bank_cursor_busy'};
            if(bank.container!==-2&&Number.isInteger(x)&&Number.isInteger(y)){
              if(input.place===true){
                const carried=tool('get_state',{fields:['inventory_counts']}).inventory_counts[87]??0;
                if(carried===0)return {error:'no_carried_piggy_bank'};
                const placed=tool('place_at',{x,y,item:'87',local:true});
                if(!placed.cells?.[0]?.verified)return {error:'bank_placement_unverified',placed};
                reclaim=carried;
              }
              const opened=tool('interact',{x,y});
              bank=readBank();
              if(bank.container!==-2)return finish({error:'piggy_bank_not_open',opened});
            }
            if(bank.container!==-2)return {error:'piggy_bank_not_open'};
            if(bank.cursor.type!==0)return finish({error:'bank_cursor_busy'});
            const stored=tool('container_action',{action:'quick_stack',expected_container:-2});
            if(stored.error)return finish(stored);
            const remaining=coins(), banked=before-remaining;
            return finish({ok:banked>0,outcome:remaining===0?'banked':banked>0?'partial':'coins_unchanged',
              banked_copper:banked,carried_copper:remaining});
            """);
        if (name == "early_exploration_route") return Template(name,
            "从当前位置比较森林、雪地、丛林天然洞路线。返回主线路点、低代价的水晶和箱子stops、原版开挖预计耗时。input.biome可指定群系。传回已选{route,crystals,loot_chests}沿路连续采集，crystals为本段新增颗数。Plan and follow a low-digging early resource route.",
            """
            if(!input?.route)return tool('early_descent',input?.biome?{biome:input.biome}:{});
            const route=input.route, wanted=input.crystals??0;
            const lifeCrystal=29;
            const count=()=>tool('get_state',{fields:['inventory_counts']}).inventory_counts[lifeCrystal]??0;
            const before=count(), visited=[];
            const points=[...route.waypoints.map(p=>({...p,line_x:p.x,line_y:p.y})),
              ...route.stops.filter(p=>p.kind==='heart'&&wanted>0||p.kind==='chest'&&input.loot_chests===true)]
              .sort((a,b)=>a.junction-b.junction);
            let last, actual=before;
            for(const point of points){
              if(wanted>0&&actual-before>=wanted)break;
              const key=point.line_x+':'+point.line_y;
              if(last!==key){
                const travel=tool('nav_to',{x:point.line_x,y:point.line_y,mode:'travel'});
                if(travel.done!==true)return {status:'blocked',reason:'resource_route_blocked',point,travel,visited,crystals:actual-before};
                last=key;
              }
              if(point.kind==='heart'){
                const result=tool('gather',{targets:[{item_type:lifeCrystal,count:actual+1,tile_names:['Heart']}],
                  source_area:{x:point.x,y:point.y,width:2,height:2}});
                const next=count();
                visited.push({x:point.x,y:point.y,kind:point.kind,gained:next-actual,outcome:result.outcome});
                actual=next;
              }else if(point.kind==='chest'){
                const result=tool('collect_treasure',{x:point.x,y:point.y});
                visited.push({x:point.x,y:point.y,kind:point.kind,looted:result.new_chest_loot_verified===true,outcome:result.outcome});
              }
            }
            return {status:wanted>0&&actual-before>=wanted?'collected':'route_finished',crystals:actual-before,visited};
            """);
        if (name == "grapple_move") return Template(name,
            "使用get_state movement_capabilities.grapple.anchors里的x/y，瞄准已复核锚点发钩。以真实挂钩和向锚点位移一起验收。成功会停留在挂钩状态。Grapple to a currently observed anchor and verify the latch and travel.",
            """
            const read=()=>tool('get_state',{fields:['player','movement_capabilities']});
            const start=read(), g=start.movement_capabilities.grapple;
            const anchor=g.anchors.find(a=>a.x===input?.x&&a.y===input?.y);
            if(!anchor)return {verified:false,outcome:'grapple_anchor_unavailable'};
            const dx=anchor.x-g.origin_x,dy=anchor.y-g.origin_y;
            const horizontal=Math.abs(dx)>=Math.abs(dy);
            const move={dx:horizontal?Math.sign(dx)*3:0,dy:horizontal?0:Math.sign(dy)*3};
            const action=tool('act',{steps:[{keys:['hook'],at:[dx,dy],until:{moved:move}}],timeout_frames:96});
            const end=read(), foot=end.movement_capabilities.grapple;
            const along=horizontal?(end.player.pos.x-start.player.pos.x)*Math.sign(dx)
              :(end.player.pos.y-start.player.pos.y)*Math.sign(dy);
            const verified=foot.latched===true&&along>=24;
            return {verified,outcome:verified?'grapple_travel_observed':'grapple_travel_unverified',
              latched:foot.latched,travel_pixels:along,action:action.outcome};
            """);
        if (name == "minecart_travel") return Template(name,
            "沿途上车或利用原版上轨钩子提速。输入x/y为铁轨格，mode为ride或boost；boost可传place_item在此格就地放一格铁轨后再右键、拉动、跳脱。ride可传direction和ride_tiles沿已确认的轨道短程行驶。Ride existing track or cancel the native track hook before mounting to gain speed.",
            """
            const {x,y,mode='ride',place_item,direction,ride_tiles}=input;
            if(mode==='boost'&&place_item!=null){
              const result=tool('place_at',{x,y,item:String(place_item),local:true});
              if(!result.cells?.[0]?.verified)return {error:'track_placement_unverified',placement:result};
            }
            const entry=tool('interact',{x,y,track_mode:mode});
            if(mode==='boost'||!['minecart_mounted','already_mounted'].includes(entry.outcome)||ride_tiles==null)return entry;
            const start=tool('get_state',{fields:['player']}).player;
            const ride=tool('act',{steps:[{keys:[direction>0?'right':'left'],until:{moved:{dx:ride_tiles,dy:0}}}],timeout_frames:150});
            const finish=tool('get_state',{fields:['player']}).player;
            const exit=finish.minecart?tool('game_input',{action:'quick_mount',enabled:false}):{mounted:false};
            const moved=(finish.pos.x-start.pos.x)*direction/16;
            return {verified:ride.outcome==='done'&&exit.mounted===false&&moved>=ride_tiles-1,
              outcome:ride.outcome,travelled_tiles:moved,vx:finish.vel.x,exit};
            """);
        if (name == "ensure_town_housing") return Template(name,
            "按世界重验记过的地表房间，优先指派空房；只补目标总数或满足等待入住的NPC。input.rooms为所需总数，x/y可指定基地锚点。Reuse verified housing before extending a settlement.",
            """
            const requested=input?.rooms??1;
            const first=tool('housing',{action:'list'});
            if(!first.ok)return first;
            const surface=first.rooms.filter(room=>room.surface);
            const anchor=Number.isInteger(input?.x)&&Number.isInteger(input?.y)?input:
                surface.find(room=>room.remembered&&room.suitable)??surface.find(room=>room.suitable)??surface[0];
            const radius=input?.radius??60;
            const local=report=>report.rooms.filter(room=>room.surface&&room.suitable&&(!anchor||
                Math.abs(room.x-anchor.x)<=radius&&Math.abs(room.y-anchor.y)<=radius));
            const rooms=local(first);
            const vacant=rooms.filter(room=>room.occupants.length===0);
            const needs=first.homeless.length+(first.eligible_npc_type?1:0);
            for(let i=0;i<Math.min(vacant.length,first.homeless.length);i++){
              const address=vacant[i], npc=first.homeless[i];
              tool('housing',{action:'assign',x:address.x,y:address.y,npc:npc.npc,npc_type:npc.npc_type});
            }
            const deficit=Math.max(requested-rooms.length,needs-vacant.length);
            if(deficit<=0)return {ok:true,outcome:'housing_available',verified_rooms:rooms.length};
            const building=deficit>1?4:1;
            const known=surface.filter(room=>!anchor||Math.abs(room.x-anchor.x)<=radius&&Math.abs(room.y-anchor.y)<=radius);
            const baseQuery={rooms:building,max_ladder:4,...(anchor?{from_x:anchor.x,from_y:anchor.y}:{})};
            let queries=[baseQuery];
            if(known.length){
              const right=Math.max(...known.map(room=>room.right??room.x+2))+3;
              const left=Math.min(...known.map(room=>room.left??room.x-2))-3;
              const row=anchor.bottom??anchor.y;
              const west=left-building*5;
              const eastQuery={rooms:building,from_x:right,from_y:row,min_x:right,max_ladder:4};
              const westQuery={rooms:building,from_x:west,from_y:row,max_x:left,max_ladder:4,dir:-1};
              queries=Math.abs(right-anchor.x)<=Math.abs(west-anchor.x)?[eastQuery,westQuery]:[westQuery,eastQuery];
            }
            let site,result,lastScan;
            for(const query of queries){
              const candidate=lastScan=tool('house_site',query);
              if(!candidate.found)continue;
              site=candidate;
              result=tool('build_house',site.build_args);
              if(!['house_site_approach_failed','house_site_has_no_construction_footing'].includes(result.error))break;
              if(query===baseQuery){
                const [x]=site.at;
                const [from_x,from_y]=site.from;
                const origin={...baseQuery,from_x,from_y};
                queries.push({...origin,min_x:x+1},{...origin,max_x:x-1});
              }
            }
            if(!site)return {ok:false,outcome:'no_expansion_site',deficit,site:lastScan};
            const shortage=result.reason?.match(/^missing_torches: have (\d+), need (\d+)/);
            if(shortage){
              const recipes=tool('recipe',{name:'Torch'}).recipes??[];
              const missing=Number(shortage[2])-Number(shortage[1]);
              const recipe=recipes.find(r=>r.amount>0&&!r.stations?.length&&r.ingredients?.some(ingredient=>ingredient.type===23)
                &&r.ingredients.every(i=>i.type===23||i.have>=Math.ceil(missing/r.amount)*i.need));
              if(recipe){
                const gel=recipe.ingredients.find(ingredient=>ingredient.type===23);
                const count=Math.ceil(missing/recipe.amount)*gel.need;
                const sources=tool('npc_drop_sources',{item_type:23,limit:100}).sources??[];
                const targets=[{item_type:23,count,npc_types:[...new Set(sources.map(source=>source.npc_type))]}];
                const supplies=tool('gather',{targets});
                let stocked=supplies.outcome==='enough';
                if(supplies.outcome==='source_unavailable'){
                  const needed=Number(shortage[2]);
                  const visited=[];
                  while(visited.length<3){
                    const candidates=tool('find_tiles',{name:'Containers',n:12,max_dist:visited.length?96:64}).tiles??[];
                    const point=candidates.find(c=>!c.locked&&!visited.some(p=>Math.abs(p.x-c.x)<=1&&Math.abs(p.y-c.y)<=1));
                    if(!point)break;
                    visited.push(point);
                    tool('collect_treasure',{x:point.x,y:point.y});
                    const counts=tool('get_state',{fields:['inventory_counts']}).inventory_counts??{};
                    stocked=(counts[8]??0)>=needed||(counts[23]??0)>=count;
                    if(stocked)break;
                  }
                }
                if(stocked)result=tool('build_house',site.build_args);
                else return {ok:false,outcome:supplies.outcome==='source_unavailable'?'source_unavailable':'construction_supply_unavailable',
                  reason:'missing_torches',item_type:23,supplies};
              }
            }
            const after=tool('housing',{action:'list'});
            const verified=local(after).length;
            return {ok:verified>=requested&&verified-rooms.length>=deficit,outcome:result.outcome??'build_not_started',
              reason:result.reason??result.error??null,verified_rooms:verified,housing:after};
            """);
        if (name == "invasion_response") return Template(name,
            "处理原版阵营入侵并按原版剩余数核验。input.defense可给已准备的安全接战位置。Fight observed invasion enemies and verify the remaining wave count.",
            """
            const before=tool('invasion_status');
            if(!before.active)return {done:true,outcome:'invasion_inactive'};
            const target=before.targets.find(npc=>npc.distance_tiles<=32);
            if(!target&&input?.defense){
              const move=tool('nav_to',{...input.defense,mode:'travel'});
              if(!move.done)return {done:false,outcome:'defense_position_unreachable',move};
            }
            const seen=tool('invasion_status');
            if(!seen.active)return {done:true,outcome:'invasion_ended',remaining:0};
            const types=[...new Set(seen.targets.filter(npc=>npc.distance_tiles<=36).map(npc=>npc.type))];
            if(!types.length)return {done:false,outcome:'no_invasion_targets_in_range',invasion:seen};
            const result=tool('fight',{npc_types:types,seconds:8,max_dist:36});
            const after=tool('invasion_status');
            return {done:!after.active,outcome:result.outcome,remaining:after.remaining,progress:after.type===before.type?before.remaining-after.remaining:null};
            """);
        if (name == "build_block_pattern") return Template(name,
            "蓝图功能暂未完成：目前只在当前站位放置8×8以内的完整砖和半砖。input含x、y、pattern（block_region的结果）。Blueprint support is incomplete: local placement only, without automatic repositioning.",
            """
            const {x,y,pattern}=input;
            const size=n=>Number.isInteger(n)&&n>=1&&n<=8;
            const key=c=>c.dx+','+c.dy;
            if(!Number.isInteger(x)||!Number.isInteger(y)||!size(pattern?.width)||!size(pattern?.height)
              ||!Array.isArray(pattern.cells)||pattern.cells.length===0
              ||pattern.cells.some(c=>!Number.isInteger(c.dx)||!Number.isInteger(c.dy)||c.dx<0||c.dy<0
                ||c.dx>=pattern.width||c.dy>=pattern.height||!Number.isInteger(c.type)||c.type<0||!['full','half'].includes(c.shape))
              ||new Set(pattern.cells.map(key)).size!==pattern.cells.length) return {ok:false,error:'invalid_block_pattern'};
            const region={x,y,width:pattern.width,height:pattern.height};
            const snapshot=()=>tool('block_region',region);
            const wanted=new Map(pattern.cells.map(c=>[key(c),c]));
            let current=snapshot();
            if(!current.ok) return current;
            const conflict=current.cells.find(c=>!wanted.has(key(c))||wanted.get(key(c)).type!==c.type
              ||c.shape!==wanted.get(key(c)).shape&&(c.shape!=='full'||wanted.get(key(c)).shape!=='half'));
            if(conflict) return {ok:false,error:'block_pattern_occupied',cell:conflict};
            const inventory=tool('inventory_review').inventory;
            const materials=new Map(inventory.filter(i=>i.create_tile>=0&&!i.favorited).map(i=>[i.create_tile,i.type]));
            const hammer=inventory.find(i=>i.hammer>0&&i.pick===0);
            const existing=new Map(current.cells.map(c=>[key(c),c]));
            const pending=pattern.cells.filter(c=>existing.get(key(c))?.shape!==c.shape);
            const missing=pending.find(c=>!existing.has(key(c))&&!materials.has(c.type));
            if(missing) return {ok:false,error:'block_material_missing',cell:missing};
            if(!hammer&&pending.some(c=>c.shape==='half')) return {ok:false,error:'hammer_missing'};
            let changed=0;
            for(const c of pending.sort((a,b)=>b.dy-a.dy||a.dx-b.dx)){
              const target={x:x+c.dx,y:y+c.dy};
              if(!existing.has(key(c))){
                const placed=tool('place_at',{...target,local:true,item:String(materials.get(c.type))});
                if(!placed.ok) return {ok:false,error:'block_placement_failed',cell:c,changed,placement:placed.cells?.[0]};
              }
              if(c.shape==='half'){
                const state=snapshot();
                const tile=state.cells?.find(tile=>key(tile)===key(c));
                if(!tile||tile.type!==c.type||tile.shape!=='full') return {ok:false,error:'hammer_target_changed',cell:c,changed};
                const currentHammer=tool('inventory_review').inventory.find(i=>i.type===hammer.type&&i.hammer>0&&i.pick===0);
                if(!currentHammer) return {ok:false,error:'hammer_missing',cell:c,changed};
                const action=tool('use_item',{...target,slot:currentHammer.slot,strict:true,duration_ticks:120,target_shape:'half'});
                if(!('verified' in action)||!action.verified) return {ok:false,error:'hammer_action_failed',cell:c,changed,action};
              }
              const actual=snapshot().cells?.find(tile=>key(tile)===key(c));
              if(!actual||actual.type!==c.type||actual.shape!==c.shape)
                return {ok:false,error:'block_pattern_cell_mismatch',cell:c,actual:actual??null,changed};
              changed++;
            }
            current=snapshot();
            const verified=current.ok&&current.cells.length===wanted.size
              &&current.cells.every(c=>wanted.get(key(c))?.type===c.type&&wanted.get(key(c))?.shape===c.shape);
            return {ok:verified,changed,verified,error:verified?null:'block_pattern_mismatch'};
            """);
        if (name == "travel_disarm_plates") return Template(name,
            "沿导航走，发现压力板且允许拆除时，在踩到之前拆掉并接回原目的地。Travel to x/y with allow_removal:true to disarm observed pressure plates in reach and resume.",
            """
            if(!Number.isInteger(input.x)||!Number.isInteger(input.y)) return {ok:false,error:'invalid_destination'};
            const route={x:input.x,y:input.y,mode:input.mode??'stand',avoid_pressure_plates:true};
            let removed=0;
            for(let i=0;i<9;i++){
              const result=tool('nav_to',route);
              if(!('error' in result)||result.error!=='navigation_near_trap'||!input.allow_removal||i===8)
                return {...result,removed};
              const fix=skill('recover_navigation',0,{error:'navigation_near_trap',allow_trigger_removal:true,local_only:true,traps:result.trap_tiles});
              if(!fix.retry) return {...result,removed,disarm:fix};
              removed+=fix.removed;
            }
            """);
        if (name == "feedback_combat") return Template(name,
            "实验性持续反馈控制。input含context、destination、instruction和上次intent/last_request；allow_navigation允许临时接管行进。Jev判断移动意图和武器，逐帧执行器持续按键，脚本异步更新；现场事实包括实际生效帧数、受阻帧数和已排队的导航按键。导航已满足移动意图时保留原轨迹。每个意图最多2秒，手动输入优先。需以实际受伤和推进效果评估。",
            """
            const keys={left:['left'],right:['right']};
            let intent=input.intent,request=input.last_request,agentReview=null;
            const stop=status=>{
              tool('set_combat',{movement_intent:{active:false}});
              return {status,request_id:request,intent:null};
            };
              const c=tool('combat_assess',{radius:20,terrain_radius:8}),p=c.player;
              if(c.boss_present||p.hp<=0)return stop('inactive');
              if(!c.targets.some(n=>n.contact_damage>0)&&!c.projectiles.length)
                return stop('no_threat');
              const weapons=[...new Map(c.targets.flatMap(n=>n.weapons).filter(w=>w.has_ammo&&w.mana_available)
                .map(w=>[w.type,w])).values()];
              const weaponChoices={keep:'Keep the current weapon selection',...Object.fromEntries(weapons.map(w=>['item_'+w.type,w.name]))};
              const questions={movement:{type:'choice',instructions:
                'Which horizontal input best handles the incoming enemies and projectiles while advancing the task? navigation_controls shows already queued route inputs, including jumps and drop-through. Choose keep_current to retain that trajectory when it already handles the encounter. A left/right choice can replace the trajectory with continuous direct steering for at most two seconds. Read terrain rows, velocity, weapon reach and destination. movement_intent reports actual applied_frames and consecutive stalled_frames. Jumping is judged independently. Terrain is current observation, not a predicted safe landing.',
                criteria:{keep_current:'Keep the current navigation or native reflex',left:'Hold left',right:'Hold right'}},
                jump:{type:'noul',instructions:
                  'Would pressing jump now clear the immediate obstacle or reduce an imminent collision with enemies or stingers? Judge the benefit using current vertical motion, overhead terrain, jump availability, landing hazards and useful route progress. The press lasts 250ms, followed by release.'},
                attention:{type:'choice',instructions:
                  'Do current equipment and local terrain permit useful progress? Request Agent review when a change in preparation is worthwhile. Movement and attacks continue during review.',
                  criteria:{continue:'Continue with current preparation.',ranged_weapon:'Prepare a practical ranged attack and usable ammunition.',
                    equipment:'Improve or equip armor, weapons or supplies.',terrain:'Change local terrain or the approach plan.'}}};
              if(weapons.length)questions.weapon={type:'choice',instructions:
                'Which available weapon can practically hit these enemies from the current terrain and distance? Account for projectile collision, reach, ammo and attack speed.',criteria:weaponChoices};
              const r=tool('jev_judge',{channel:'feedback_combat',context:input.context,interval_ms:input.interval_ms??250,
                max_age_ms:input.max_age_ms??1000,questions,state:{instruction:input.instruction,destination:input.destination,
                  player:p,execution:input.execution,targets:c.targets.map(({weapons,...n})=>n),projectiles:c.projectiles,weapons,
                  terrain:c.terrain,recent_damage:c.recent_damage,fall_forecast:c.fall_forecast,movement_intent:c.movement_intent,
                  navigation_controls:c.navigation_controls,
                  coordinates:'Player pos and velocity use world pixels and pixels/frame. Enemy/projectile positions and destination use tiles, 16 pixels/tile. x increases right; y increases down.'}});
              if(r.status==='failed')return {...stop('failed'),error:r.result.error};
              if(r.status==='ready'&&r.request_id!==request){
                request=r.request_id;
                intent={context:input.context,choice:r.result.answers.movement.choice,
                  jump:(r.result.answers.jump?.noul??0)>.5,
                  weapon:r.result.answers.weapon?.choice,expires:Date.now()+Math.max(0,(input.max_age_ms??1000)-(r.request_age_ms??0))};
                const attention=r.result.answers.attention?.choice;
                if(attention&&attention!=='continue')agentReview={
                  key:attention+':'+(attention==='terrain'?input.context:weapons.map(w=>w.type+':'+w.has_ammo).sort().join(',')),
                  reason:attention==='ranged_weapon'?'Prepare a practical ranged attack and usable ammunition':'Decision model requests '+attention+' preparation',
                  evidence:{request_id:request,tick:c.tick,player:p,weapons,targets:c.targets.map(({weapons,...n})=>n),terrain:c.terrain}};
                print({decision:'feedback_combat',request,choice:intent.choice,jump:intent.jump,weapon:intent.weapon,model_ms:r.result.elapsed_ms});
              }
              if(!intent||intent.context!==input.context||Date.now()>=intent.expires)
                return stop(r.status);
              const desired=[...(keys[intent.choice]??[]),...(intent.jump?['jump']:[])];
              const settings={movement_intent:desired.length?{context:input.context,request_id:request,
                keys:desired,allow_navigation:input.allow_navigation===true,
                expires_ms:Math.min(2000,Math.max(1,Math.floor(intent.expires-Date.now())))}:{active:false}};
              if(intent.weapon?.startsWith('item_')){
                const type=Number(intent.weapon.slice(5));
                if(weapons.some(w=>w.type===type))settings.weapon_type=type;
              }
              const result=tool('set_combat',settings);
              return {status:result.error?'blocked':'submitted',request_id:request,intent:result.error?null:intent,
                agent_review:agentReview,evidence:result.movement_intent};
            """);
        if (name == "craft_batch") return Template(name,
            "连续制作并核验库存。input.items为1..8项{item_type,count}，count是期望随身库存总数。可传已观察的station:{x,y}，或在材料和条件齐备、制作站类型明确时自动搜索附近已放置的站。到原版判定可制作即停下制作；反应处理器传finish_approach:true，到站再查原版配方。保留部分成果和失败证据。",
            """
            if(!Array.isArray(input.items)||!input.items.length||input.items.length>8
              ||input.items.some(i=>!Number.isInteger(i.item_type)||i.item_type<=0||!Number.isInteger(i.count)||i.count<=0))
              throw new Error('craft_batch needs 1..8 items with positive integer item_type and inventory count');
            if(input.station&&(!Number.isInteger(input.station.x)||!Number.isInteger(input.station.y)))
              throw new Error('station needs observed integer tile coordinates');
            const counts=()=>{
              const observed=tool('gather_observe',{targets:input.items});
              if(observed.error)throw new Error(JSON.stringify(observed));
              return observed.counts;
            };
            const completed=[];
            for(const item of input.items){
              const before=counts()[item.item_type]??0;
              if(before>=item.count){completed.push({item_type:item.item_type,actual:before,already_owned:true});continue;}
              const catalog=tool('game_catalog',{kind:'item',name:String(item.item_type)});
              const name=catalog.matches?.find(m=>m.type===item.item_type)?.internal;
              if(!name)return {status:'needs_review',error:'item_name_unresolved',item,completed,evidence:catalog};
              const query=()=>tool('recipe',{name});
              let approach;
              let available=query();
              if(available.error)return {status:'needs_review',error:available.error,item,completed,evidence:available};
              if(!available.recipes?.some(r=>r.can_craft_now===true)){
                let station=input.station;
                if(!station){
                  const types=new Set(available.recipes?.filter(r=>r.stations?.length===1&&r.stations[0].tile
                    &&Array.isArray(r.ingredients)&&r.ingredients.every(i=>i.have>=i.need)
                    &&(r.conditions??[]).every(c=>c.met===true)).map(r=>r.stations[0].tile));
                  if(types.size===1){
                    const found=tool('find_tiles',{name:[...types][0],n:1,max_dist:64});
                    station=found.tiles?.[0];
                  }
                }
                if(station){
                  const target={x:station.x,y:station.y,mode:'stand'};
                  const arrival=input.finish_approach===true?tool('nav_to',target)
                    :navigate_until(target,()=>query().recipes?.some(r=>r.can_craft_now===true)===true);
                  if(arrival.done!==true&&arrival.condition_met!==true)return {status:'needs_review',error:'station_approach_failed',item,completed,evidence:arrival};
                  approach={condition_met:arrival.condition_met===true,arrived:arrival.done===true};
                  available=query();
                }
              }
              if(!available.recipes?.some(r=>r.can_craft_now===true))
                return {status:'needs_review',error:'recipe_not_available',item,completed,evidence:available};
              const made=tool('craft_into_inventory',{name,amount:item.count-before});
              const actual=counts()[item.item_type]??0;
              if(actual<item.count)return {status:'needs_review',error:made.error??'craft_target_not_met',item,actual,completed,evidence:made};
              completed.push({item_type:item.item_type,actual,gained:actual-before,...(approach?{approach}:{})});
            }
            return {status:'completed',completed};
            """);
        if (name == "restock_ammo") return Template(name,
            "Replenish a recently used weapon from a native recipe during a safe break. Pass the ammo_supply evidence.",
            """
            const now=tool('get_state',{fields:['ammo_supply']}).ammo_supply;
            if(now?.weapon_type!==input.weapon_type||now.units!==0) return {status:'supply_changed'};
            for(const type of now.ammo_item_types??[]){
              const result=skill('craft_batch',0,{items:[{item_type:type,count:1}],finish_approach:true});
              print({ammo_weapon:now.weapon_type,ammo_type:type,outcome:result.status,error:result.error});
              if(result.status==='completed') return {status:result.status};
            }
            return {status:'no_local_recipe'};
            """);
        if (name == "resource_intents") return Template(name,
            "多目标采集的局部意图循环。input含已查证来源的targets（gather格式），可选destination、chests（已观察的x/y）、source_area、instruction和max_actions。后台Jev在赶路期间预选采集/拾取/开箱；临时处理后恢复原行动。每次采集以库存增长验证，目标数量按真实库存验收。返回blocked保留证据；来源耗尽需要Agent提供新目的地或策略。",
            """
            const config=input;
            if(!Array.isArray(config.targets)||!config.targets.length||config.targets.length>8||(config.chests?.length??0)>6)
              throw new Error('resource_intents needs 1..8 verified resource targets and at most six observed chests');
            const count=(s,type)=>s.counts[type]??0;
            const distance=(s,p)=>Math.hypot(s.player.pos.x/16-p.x,s.player.pos.y/16-p.y);
            return intents({instruction:config.instruction,max_actions:config.max_actions,
              observe:()=>{
                const s=tool('get_state',{fields:['player','inventory_counts','buffs','movement_capabilities']});
                const sources=tool('gather_observe',{targets:config.targets,source_area:config.source_area});
                return {player:s.player,counts:s.inventory_counts,buffs:s.buffs,movement:s.movement_capabilities,
                  sources:sources.candidates.filter(c=>!c.blocked_reason&&c.can_pickup!==false).slice(0,24),
                  terrain:tool('inspect_terrain',{radius:6})};
              },
              done:s=>config.targets.every(t=>count(s,t.item_type)>=t.count),
              candidates:s=>{
                const choices=[],travelling=config.destination&&distance(s,config.destination)>6;
                if(travelling) choices.push({id:'travel',description:'Continue to the prepared resource area',baseline:true,
                  evidence:{destination:config.destination,distance:distance(s,config.destination)},
                  run:()=>tool('nav_to',config.destination),verify:(r,b,a)=>r.done===true&&distance(a,config.destination)<=6});
                for(const target of config.targets){
                  const actual=count(s,target.item_type),sources=s.sources.filter(c=>c.item_type===target.item_type);
                  if(actual>=target.count||!sources.length) continue;
                  choices.push({id:'resource_'+target.item_type,version:JSON.stringify([actual,...sources.map(c=>c.id).sort()]),
                    description:'Collect one more unit of resource '+target.item_type,baseline:!travelling,detour:!!travelling,
                    evidence:{target,actual,sources:sources.slice(0,3)},
                    run:()=>tool('gather',{targets:[{...target,count:actual+1}],source_area:config.source_area}),
                    verify:(r,b,a)=>count(a,target.item_type)>count(b,target.item_type)});
                }
                for(const chest of config.chests??[]){
                  const assessed=tool('opportunity_assess',chest);
                  if(!assessed.ok||distance(s,chest)>40) continue;
                  choices.push({id:'chest_'+chest.x+'_'+chest.y,description:'Loot the observed nearby chest',detour:true,baseline:!choices.some(c=>c.baseline),
                    evidence:{chest,assessment:assessed},run:()=>tool('collect_treasure',chest),
                    verify:r=>!r.error&&Object.values(r.got??{}).some(n=>n>0)});
                }
                return choices;
              }});
            """);
        if (name == "combat_loadout") return Template(name,
            "内置随身武器判断，可直接调用revision=0。input含combat_assess返回的combat、instruction及last_request；Jev从含弹药与射界事实的武器中选择。背包武器换入已有武器槽或空快捷栏槽，交换前刷新type/prefix/stack，保留原物品；无合适槽位返回needs_review。原动作在判断期间继续。",
            """
            const c=input.combat??tool('combat_assess',{radius:15});
            if(c.preferred_weapon_type>0&&!c.contextual_weapon) return {status:'weapon_locked'};
            const recommend=scene=>(scene.targets??[]).filter(n=>n.attackable).flatMap(n=>{
              const hitting=(n.weapons??[]).filter(w=>w.has_ammo&&w.mana_available&&w.line_or_reach_passed);
              const best=weapons=>weapons.sort((a,b)=>b.estimated_damage_per_second-a.estimated_damage_per_second||
                Number(a.consumable)-Number(b.consumable)||a.slot-b.slot)[0];
              return [best(hitting.filter(w=>w.projectile_type<=0)),best(hitting.filter(w=>w.projectile_type>0))].filter(Boolean);
            });
            const usable=[...new Map(recommend(c).map(w=>[w.slot,w])).values()].sort((a,b)=>a.slot-b.slot);
            if(!usable.some(w=>w.slot>=10)) return {status:'no_backpack_weapon'};
            const criteria={keep:'Keep the current loadout while continuing the task.',
              ...Object.fromEntries(usable.map(w=>['slot_'+w.slot,w.slot<10?'Select the weapon in this hotbar slot.':'Swap the weapon in this backpack slot into the hotbar and select it.']))};
            const r=tool('jev_judge',{channel:'loadout',context:'task-loadout',interval_ms:1500,max_age_ms:1500,
              state:{instruction:input.instruction,combat:c,weapons:usable},questions:{response:{type:'choice',
                instructions:'Which available weapon best supports the current task and nearby threats? Match each slot option to its weapon in state.weapons. Compare hit reach and estimated DPS after target defense and current ammunition. Use the current enemy and terrain. Moving a backpack weapon costs one inventory swap.',criteria}}});
            if(r.status==='pending'||r.request_id===input.last_request) return {status:r.status};
            if(r.status==='failed') return {request_id:r.request_id,error:r.result.error};
            const choice=r.result.answers.response.choice;
            if(choice==='keep') return {request_id:r.request_id,status:'kept'};
            const selected=r.input_state.weapons.find(w=>'slot_'+w.slot===choice);
            const now=tool('combat_assess',{radius:15});
            const current=recommend(now).find(w=>w.slot===selected.slot&&w.type===selected.type
              &&w.prefix===selected.prefix&&w.stack===selected.stack&&w.has_ammo&&w.mana_available);
            if(!current||now.preferred_weapon_type>0&&!now.contextual_weapon)
              return {request_id:r.request_id,status:'weapon_changed'};
            if(current.slot<10&&current.type===now.preferred_weapon_type)
              return {request_id:r.request_id,status:'kept',weapon_type:current.type};
            if(current.slot>=10){
              const inventory=tool('get_state',{fields:['inventory_slots']}).inventory_slots;
              const hotbar=now.targets.flatMap(n=>n.weapons).filter(w=>w.slot<10);
              const destination=inventory.find(i=>i.slot<10&&i.type===0)
                ??hotbar.find(w=>w.type===now.preferred_weapon_type)??hotbar[0];
              if(!destination) return {request_id:r.request_id,status:'needs_review',reason:'no_hotbar_weapon_or_empty_slot'};
              const from=inventory.find(i=>i.slot===current.slot),to=inventory.find(i=>i.slot===destination.slot);
              const identity=i=>({type:i.type,prefix:i.prefix,stack:i.stack});
              if(!from||!to||from.type!==current.type||from.prefix!==current.prefix||from.stack!==current.stack||to.type!==destination.type)
                return {request_id:r.request_id,status:'weapon_changed'};
              const moved=tool('inventory_swap',{src:from.slot,dst:to.slot,expected_src:identity(from),expected_dst:identity(to)});
              if(moved.error) return {request_id:r.request_id,error:moved.error};
            }
            const applied=tool('set_combat',{weapon_type:current.type,contextual_weapon:true});
            print({decision:'loadout',request:r.request_id,choice,weapon_type:current.type,
              model_ms:r.result.elapsed_ms,swapped_from:current.slot>=10?current.slot:null,applied:!applied.error,error:applied.error});
            return {request_id:r.request_id,status:applied.error?'needs_review':'selected',weapon_type:current.type,error:applied.error};
            """);
        if (name == "combat_approach") return Template(name,
            "选择有射界的交战站位。input含npc、npc_type、可选min_distance_tiles（默认4格）。复用npc_combat_observe的原版射程、当前武器许可及支撑测量，检查落脚危险，导航到站位后刷新目标及射界。一次最多移动到一个站位；返回ready才可继续攻击或恢复原采集。可修改并保存同名技能。",
            """
            const query={npc:input.npc,npc_type:input.npc_type};
            const scene=tool('npc_combat_observe',query);
            if(scene.error) return {status:'needs_review',reason:scene.error};
            const maximum=input.max_distance_tiles??40;
            if(scene.current_weapon_types?.length&&scene.distance_tiles<=maximum)
              return {status:'ready',weapon_types:scene.current_weapon_types};
            const positions=scene.terrain.stance_probes.filter(p=>p.body_fits&&p.supported!==false&&p.weapon_types?.length
              &&p.target_distance_tiles>=(input.min_distance_tiles??4)&&p.target_distance_tiles<=maximum)
              .sort((a,b)=>a.player_distance_tiles-b.player_distance_tiles);
            for(const p of positions){
              const x=p.support_x,y=p.support_y-1;
              const safety=tool('opportunity_assess',{x,y});
              if(!safety.ok||safety.hazards.some(h=>Math.abs(h.x-x)<=2&&Math.abs(h.y-y)<=3)) continue;
              const moved=tool('nav_to',{x,y,mode:'stand'});
              if(!moved.done) return {status:'needs_review',reason:'stance_unreached',x,y,movement:moved};
              const current=tool('npc_combat_observe',query);
              const ready=current.current_weapon_types?.length&&current.distance_tiles<=maximum;
              return {status:ready?'ready':'needs_review',
                reason:current.error??(ready?null:'target_or_shot_changed'),
                npc:input.npc,npc_type:input.npc_type,x,y,weapon_types:current.current_weapon_types??[]};
            }
            return {status:'needs_review',reason:'no_observed_firing_position',npc:input.npc,npc_type:input.npc_type};
            """);
        if (name == "passing_chest") return Template(name,
            "Inspect a short chest detour and verify loot before continuing the route.",
            """
            const choices=[],skipped=[];
            for(const chest of input.chests){
              const key=chest.x+':'+chest.y;
              if((chest.in_reach&&!input.context)||input.attempted?.includes(key)||Object.hasOwn(input.tried??{},key))continue;
              const route=tool('opportunity_assess',{x:chest.x,y:chest.y,destination:input.destination});
              if(!route.ok||!route.route_relation)continue;
              const unsafe=!chest.in_reach&&(route.direct_corridor_needs_air===true
                  ||route.hazards?.some(h=>h.on_direct_corridor&&['lava','trap_tile','falling_block','burning_contact'].includes(h.kind)));
              if(unsafe&&!input.context){
                skipped.push(chest);
                continue;
              }
              const extra=route.route_relation.extra_direct_distance;
              choices.push({chest,key,extra,distance:route.approach_direct_distance,unsafe,route});
            }
            choices.sort((a,b)=>(a.chest.route_cost??Infinity)-(b.chest.route_cost??Infinity)||a.extra-b.extra||a.distance-b.distance);
            const choice=choices[0];
            for(const chest of skipped.slice(0,3))
              print({decision:'chest',x:chest.x,y:chest.y,choice:'pass',reason:'unsafe_approach'});
            if(!choice)return {key:null};
            const {chest,key,route,unsafe}=choice;
            let reason='passing_detour';
            if(input.context){
              const {player,targets,projectiles,fall_forecast,boss_present}=tool('combat_assess',{radius:15});
              const r=skill('opportunity_decision',0,{scene:{instruction:input.goal,destination:input.destination,
                combat:{player,fall_forecast,boss_present,
                  targets:targets?.map(({name,distance_tiles,contact_damage,attackable})=>({name,distance_tiles,contact_damage,attackable})),
                  projectiles:projectiles?.map(({type,damage,distance_tiles,velocity})=>({type,damage,distance_tiles,velocity}))}},
                opportunity:{chest:true,point:chest},assessment:route,config:{},context:input.context+':'+key,primary:'nav_to'});
              if(r.take==null&&!r.unavailable)return {key:null};
              const unsafeFallback=unsafe||boss_present===true||projectiles?.length>0
                ||targets?.some(n=>n.attackable&&n.contact_damage>0&&n.distance_tiles<=5)||(fall_forecast?.damage??0)>0;
              if(r.take===false)return {key,attempt:true};
              if(r.unavailable&&unsafeFallback){
                print({decision:'chest',x:chest.x,y:chest.y,choice:'pass',reason:'unsafe_approach'});
                return {key,attempt:null};
              }
              if(r.take===true)reason='model_choice';
            }
            if(reason!=='model_choice')print({decision:'chest',x:chest.x,y:chest.y,choice:'take',reason});
            const result=tool('collect_treasure',{x:chest.x,y:chest.y,passing:true});
            const outcome=result.error??result.outcome;
            print({opportunity:'passing_chest',x:chest.x,y:chest.y,verified:result.new_chest_loot_verified===true,
              outcome});
            const retryable=['survival_escape_reobserve','navigation_contact_escape','interrupted_by_death'].includes(outcome);
            const verified=result.new_chest_loot_verified===true;
            return {key,verified,retryable,attempt:retryable?null:true};
            """);
        if (name == "passing_plant") return Template(name, "Gather a nearby usable plant variant needed by the current plan.",
            """
            const s=input.state??tool('get_state',{fields:['task_loot_needs','inventory_counts']});
            const sources=[{item:331,name:'JunglePlants',frame:144}];
            for(const source of sources){
              if(!s.task_loot_needs?.[source.item])continue;
              const found=tool('find_tiles',{name:source.name,frame_x:source.frame,n:4,max_dist:8});
              for(const tile of found.tiles??[]){
                const key=tile.x+':'+tile.y;
                if(input.attempted?.includes(key))continue;
                const route=tool('opportunity_assess',{x:tile.x,y:tile.y,destination:input.destination});
                if(!route.ok||route.hazards?.some(h=>h.on_direct_corridor))continue;
                const result=tool('gather',{targets:[{item_type:source.item,count:(s.inventory_counts?.[source.item]??0)+1,
                  tile_names:[source.name],tile_frame_x:source.frame}],source_area:{x:tile.x,y:tile.y,width:1,height:1}});
                print({opportunity:'passing_plant',key,item:source.item,outcome:result.outcome,verified:result.outcome==='enough'});
                return {key};
              }
            }
            return {key:null};
            """);
        if (name == "safety_reactions") return Template(name,
            "默认任务反应：近敌时用原生推演候选联合选择短程走位与武器，覆盖导航和等待模型期间。复核并拆除可达压力板与近身接触伤害物，验证后续接。安全时用原版配方补足已用尽的弹药。近期受击且血量下降时，Jev结合当前任务、冷却、敌人与地形判断是否用已有回城道具脱险。遵守权限；可修改此JS并用task_policy替换。",
            """
            let survivalRequest=null,movementRequest=null,movementIntent=null,idleDestination=null,loadoutRequest=null;
            let recalledAfterDamage=null, recallCompletedAt=null, recallLanding=null;
            let lastRailAttempt=0;
            let lastLootScan=0,lootPending=false,ammo;
            const recentLoot=new Map();
            const attemptedChests={};
            const plants=[];
            const options=typeof input==='undefined'?{}:input??{};
            const useMinecart=options.use_minecart!==false,allowRecall=options.allow_recall!==false;
            const feedbackIdle=options.feedback_idle===true,feedbackNavigation=options.feedback_navigation===true;
            let movementProgramName=null;
            let progressPollAt=0,progress={};
            const movementContext='survival-combat:'+Date.now();
            on('ammo_low',e=>({handled:!!(ammo=e.evidence)}));
            on('tick',event=>{
              const action=event.execution, currentTool=action?.tool, traveling=currentTool==='nav_to';
              const c=tool('combat_assess',{radius:15,...(traveling&&!event.exploration_opportunities?{passing_chests:true}:{})}),p=c.player;
              const objective=()=>event.goal?.objective??tool('get_state',{fields:['codex_goal']}).codex_goal?.native?.objective;
              let agentReview=null;
              const handled=()=>({handled:true,agent_review:agentReview});
              if(options.allow_detours!==false&&!p.fishing&&['nav_to','idle','fight'].includes(currentTool)&&!c.boss_present
                  &&!c.projectiles?.length&&!c.targets?.some(n=>n.attackable&&n.contact_damage>0&&n.distance_tiles<=5)
                  &&!p.dead&&!p.suffocating&&(c.fall_forecast?.damage??0)<=0&&(event.opportunity_ready||lootPending||Date.now()-lastLootScan>=1000)){
                lootPending=false;
                lastLootScan=Date.now();
                if(ammo?.units===0){skill('restock_ammo',0,ammo);ammo=null;return handled();}
                for(const [generation,at] of recentLoot) if(lastLootScan-at>=12000) recentLoot.delete(generation);
                const ambient=event.exploration_opportunities?tool('__exploration_opportunity',{}):{};
                if(ambient.id){
                  let result={error:'opportunity_execution_interrupted'};
                  try{
                    if(ambient.on_route){
                      result=ambient.kind==='chest'?tool('collect_treasure',{x:ambient.x,y:ambient.y,passing:true})
                        :tool('mine',{dir:ambient.mine_dir,target_x:ambient.x,target_y:ambient.y});
                      return handled();
                    }
                    if(ambient.kind==='chest'){
                      result=tool('nav_to',{x:ambient.x,y:ambient.y,mode:'interact',avoid_pressure_plates:true});
                      if(!result.done)return handled();
                    }else if(ambient.approach&&(ambient.reachability==='excavation_route_estimate'
                        ||ambient.reachability==='open_route_estimate'&&ambient.kind!=='drop')){
                      result=tool('nav_to',{x:ambient.approach[0],y:ambient.approach[1],mode:'stand',avoid_pressure_plates:true,
                        ...(ambient.tile_type!=null?{collect_target:{x:ambient.x,y:ambient.y,type:ambient.tile_type}}:{})});
                      if(!result.done&&!result.condition_met)return handled();
                    }
                    if(ambient.kind==='chest') result=tool('collect_treasure',{x:ambient.x,y:ambient.y,passing:true});
                    else if(ambient.item_type!=null){
                      const target={item_type:ambient.item_type,count:ambient.count_before+1};
                      if(ambient.tile_name) target.tile_names=[ambient.tile_name];
                      result=tool('gather',{targets:[target],source_area:{x:ambient.x-1,y:ambient.y-1,width:3,height:3},seconds:12});
                    }else result=tool('mine',{dir:ambient.mine_dir,target_x:ambient.x,target_y:ambient.y});
                  }finally{
                    tool('__exploration_opportunity',{id:ambient.id,result:{outcome:result.outcome,error:result.error,
                      new_chest_loot_verified:result.new_chest_loot_verified}});
                  }
                  return handled();
                }
                if(!ambient.active&&traveling&&c.passing_chests?.length){
                  const r=skill('passing_chest',0,{chests:c.passing_chests,tried:attemptedChests,
                    destination:action.args,goal:event.goal,context:movementContext});
                  if(r.attempt)attemptedChests[r.key]=true;
                  if(r.verified||r.retryable)return handled();
                }
                const drops=(ambient.active?[]:tool('nearby_drops',{radius:25}).drops??[]).filter(d=>d.can_pickup&&d.pickup_approach
                  &&!(d.liquid_type===1&&d.liquid_amount>0));
                const s=!ambient.active&&(traveling||drops.length)?tool('get_state',{fields:['task_loot_needs','inventory_counts']}):null;
                const needs=s&&Object.hasOwn(s,'task_loot_needs')?s.task_loot_needs:null;
                if(traveling&&needs?.[331]){
                  const {key}=skill('passing_plant',0,{state:s,attempted:plants});
                  if(key){plants.push(key);return handled();}
                }
                if(drops.length){
                  const needed=d=>Boolean(needs?.[d.item_type]);
                  let s=null;
                  for(const drop of drops.sort((a,b)=>Number(needed(b))-Number(needed(a))
                      ||a.pickup_approach.cost-b.pickup_approach.cost||a.distance_tiles-b.distance_tiles)){
                    if(recentLoot.has(drop.generation))continue;
                    const destination=traveling?action.args:null;
                    const approach=drop.pickup_approach;
                    const route=tool('opportunity_assess',{x:approach.x,y:Math.max(1,approach.y-1),...(destination?{destination}:{})});
                    if(!route.ok||route.hazards?.some(h=>h.on_direct_corridor&&
                        (['lava','falling_block','trap_tile'].includes(h.kind)
                        ||!needed(drop)&&['contact_damage','burning_contact'].includes(h.kind))))continue;
                    let equip=null,use=false;
                    if(!needed(drop)){
                      s??=tool('get_state',{fields:['equipment_slots','inventory_slots','buffs','codex_goal']});
                      const worn=drop.armor?s.equipment_slots.find(i=>i.slot===drop.armor.slot&&i.unlocked):null;
                      const canEquip=Boolean(worn&&(worn.type!==drop.item_type||worn.prefix!==drop.armor.prefix));
                      const canUse=Boolean(drop.properties?.consumable&&drop.properties.buff_type>0&&drop.properties.buff_time_ticks>0
                        &&!(drop.properties.damage>0)&&!(drop.properties.projectile_type>0));
                      if(canEquip&&worn.type===0) equip=worn;
                      else{
                        const r=tool('jev_judge',{channel:'loot_equipment',
                          context:[drop.generation,drop.item_type,drop.prefix,worn?.type,worn?.prefix].join(':'),
                          interval_ms:10000,max_age_ms:4000,
                          state:{objective:s.codex_goal?.native?.objective??null,
                            dropped:{name:drop.name,type:drop.item_type,stack:drop.stack,armor:drop.armor??null,...drop.properties},
                            player:p,buffs:s.buffs,
                            carried:s.inventory_slots.filter(i=>i.type>0).map(({name,type,stack})=>({name,type,stack})),
                            equipped:s.equipment_slots.filter(i=>i.slot<3),
                            approach_tiles:route.approach_direct_distance,open_approach_cost:approach.cost,
                            detour_tiles:route.route_relation?.extra_direct_distance??null},
                          questions:{response:{type:'choice',instructions:'Is this detour worth it for the objective, including gear, ammo, buffs and supplies?',
                            criteria:{keep:'Keep for later use.',skip:'Leave the item.',
                              ...(canEquip?{equip:'Equip the upgrade.'}:{}),
                              ...(canUse?{use:'Use for its buff now.'}:{})}}}});
                        if(r.status==='pending'){
                          lootPending=r.in_flight??true;
                          break;
                        }
                        const choice=r.result?.answers?.response?.choice;
                        if(choice==='equip'&&canEquip)equip=worn;
                        else if(choice==='use'&&canUse)use=true;
                        else if(choice!=='keep'){
                          recentLoot.set(drop.generation,lastLootScan);
                          break;
                        }
                      }
                    }
                    const before=equip||use?s.inventory_slots:null;
                    recentLoot.set(drop.generation,lastLootScan);
                    const target={item_type:drop.item_type,count:drop.inventory_count+1};
                    const result=tool('gather',{targets:[target],source_area:{x:drop.x-2,y:drop.y-2,width:5,height:5}});
                    if((equip||use)&&result.outcome==='enough'){
                      const inventory=tool('get_state',{fields:['inventory_slots']}).inventory_slots;
                      const picked=inventory.find(i=>i.slot<50&&i.type===drop.item_type&&i.prefix===(drop.prefix??drop.armor?.prefix)
                        &&!before.some(slot=>slot.slot===i.slot&&slot.type===i.type&&slot.prefix===i.prefix&&slot.stack===i.stack));
                      if(picked&&equip){
                        const swap=tool('equip_item',{inventory_slot:picked.slot,equipment_slot:equip.slot,
                          expected_inventory:{type:picked.type,prefix:picked.prefix,stack:picked.stack},
                          expected_equipment:{type:equip.type,prefix:equip.prefix,stack:equip.stack}});
                        print({opportunity:'armor_drop',item_type:drop.item_type,outcome:swap.outcome??swap.error});
                      }else if(picked&&use){
                        const player=tool('get_state',{fields:['player']}).player;
                        const consumed=tool('use_item',{slot:picked.slot,x:Math.floor(player.pos.x/16),y:Math.floor(player.pos.y/16),duration_ticks:30});
                        print({opportunity:'buff_drop',item_type:drop.item_type,outcome:consumed.outcome??consumed.error});
                      }
                    }else print({opportunity:needed(drop)?'task_drop':'loot_drop',item_type:drop.item_type,outcome:result.outcome});
                    return handled();
                  }
                }
              }
              if(!c.boss_present&&c.targets?.some(n=>n.attackable&&n.contact_damage>0
                  &&n.weapons?.some(w=>w.slot>=10&&w.has_ammo&&w.mana_available))){
                const loadout=skill('combat_loadout',programs.combat_loadout.revision,{combat:c,instruction:objective(),last_request:loadoutRequest});
                loadoutRequest=loadout.request_id??loadoutRequest;
              }
              let destination=traveling?action.args:null;
              if(useMinecart&&destination&&!(destination.follow_teammate&&options.defer_follow_ride)
                  &&(destination.mode==null||destination.mode==='travel')
                  &&c.rail_routes?.length&&!c.boss_present&&!c.targets?.some(n=>n.attackable&&n.contact_damage>0&&n.distance_tiles<5)
                  &&!c.projectiles?.length&&Date.now()-lastRailAttempt>=5000){
                const rail=c.rail_routes.find(r=>Math.abs(r.y-destination.y)<=8&&(destination.x-r.x)*r.direction>=r.ride_tiles+4);
                if(rail){
                  lastRailAttempt=Date.now();
                  const rode=skill('minecart_travel',0,rail);
                  print({decision:'minecart',route:rail,receipt:rode});
                  return handled();
                }
              }
              const construction=currentTool==='place_at'&&!action.args?.local;
              if(construction)destination=action.args?.x!=null&&action.args?.y!=null
                ?{x:action.args.x,y:action.args.y}:{x:Math.floor(p.pos.x/16),y:Math.floor(p.pos.y/16)};
              const idle=['idle','fight'].includes(currentTool)
                ||currentTool==='gather'&&action.phase==='observe_sources';
              const close=c.targets?.filter(n=>n.attackable&&n.contact_damage>0&&n.distance_tiles<12)??[];
              const simpleFight=c.defense_permitted&&close.length===1&&close[0].distance_tiles<=4
                &&p.hp>4*close[0].contact_damage&&!c.projectiles?.length&&(c.fall_forecast?.damage??0)<=0
                &&close[0].weapons.some(w=>w.slot<10&&!w.consumable&&w.mana_available&&w.has_ammo&&w.line_or_reach_passed
                  &&(!c.preferred_weapon_type||c.contextual_weapon||c.preferred_weapon_type===w.type)
                  &&Math.max(1,w.damage-Math.ceil((close[0].defense??0)/2))*2>=close[0].hp);
              if(!idle)idleDestination=null;
              if(!idle&&!destination)movementIntent=null;
              if(simpleFight)movementIntent=null;
              if(!simpleFight&&!c.boss_present&&(destination||idle)&&(c.targets?.some(n=>n.contact_damage>0&&n.distance_tiles<12)
                  ||c.projectiles?.length||(c.fall_forecast?.damage??0)>0)){
                if(idle) destination=idleDestination??={x:Math.floor(p.pos.x/16),y:Math.floor(p.pos.y/16)};
                const useFeedback=(idle&&feedbackIdle&&currentTool!=='gather'||feedbackNavigation&&traveling)
                  &&(c.targets?.some(n=>n.contact_damage>0)||c.projectiles?.length);
                const selectedProgram=useFeedback?'feedback_combat':'joint_combat';
                if(movementProgramName!==selectedProgram){
                  movementProgramName=selectedProgram;movementRequest=null;movementIntent=null;
                }
                const intent=skill(selectedProgram,programs[selectedProgram].revision,{context:movementContext+':'+(idle?'idle:':'route:')+destination.x+':'+destination.y,
                  destination,execution:action,allow_cover:!construction,allow_navigation:feedbackNavigation,
                  recover_in_shelter:true,
                  instruction:objective()??'Continue the current task while staying alive.',last_request:movementRequest,intent:movementIntent});
                movementRequest=intent.request_id??movementRequest;
                movementIntent=intent.intent??null;
                agentReview=intent.agent_review??null;
              }
              if(!c.boss_present&&event.goal?.status==='active'&&(progress.pending||Date.now()-progressPollAt>=1000)){
                progressPollAt=Date.now();
                progress=skill('review_goal_progress',0,{goal:event.goal,player:p,prior:{id:progress.id,last:progress.last},
                  execution:{tool:currentTool,phase:action?.phase,x:action?.args?.x,y:action?.args?.y}});
                agentReview=progress.review??agentReview;
              }
              const damageTick=c.recent_damage?.tick;
              if(!allowRecall||c.boss_present||p.near_recall_destination||p.hp>p.max_hp*.30
                  ||recallLanding&&Math.hypot(p.pos.x/16-recallLanding.x,p.pos.y/16-recallLanding.y)<=16
                  ||damageTick==null||c.tick-damageTick>120||damageTick===recalledAfterDamage
                  ||recallCompletedAt!=null&&damageTick<=recallCompletedAt) return handled();
              const s=tool('get_state',{fields:['player','inventory_slots','healing_items','codex_goal']});
              const recall=s.inventory_slots.find(i=>[50,2350,3199].includes(i.type)&&i.stack>0);
              if(!recall||s.player.hp>s.player.max_hp*.30) return handled();
              const r=tool('jev_judge',{channel:'survival',context:'task-survival:'+recallCompletedAt,interval_ms:500,max_age_ms:1000,
                state:{objective:s.codex_goal?.native?.objective,elapsed_seconds:s.codex_goal?.host_wall_elapsed_seconds,
                  combat:c,player:s.player,healing_items:s.healing_items,terrain:tool('inspect_terrain',{radius:8}),recall,
                  coordinates:'Player positions are world pixels; enemy x/y and terrain cells are world tiles (16 pixels). Terrain rows start at terrain.origin; x right, y down.'},questions:{response:{type:'choice',
                  instructions:'Choose whether to recall to spawn. Weigh health, potion cooldown, incoming damage, escape routes and the cost of returning to the task. Respect goal constraints.',
                  criteria:{continue:'Keep moving and defending.',recall:'Recall now to survive.'}}}});
              if(r.status!=='ready'||r.request_id===survivalRequest) return handled();
              survivalRequest=r.request_id;
              if(r.input_state?.combat?.recent_damage?.tick!==damageTick) return handled();
              print({decision:'survival',request:r.request_id,choice:r.result.answers.response.choice,model_ms:r.result.elapsed_ms});
              if(r.result.answers.response.choice==='recall'){
                recalledAfterDamage=c.recent_damage.tick;
                const x=Math.floor(s.player.pos.x/16),y=Math.floor(s.player.pos.y/16);
                const used=tool('use_item',{slot:recall.slot,x,y,duration_ticks:120});
                const after=used.state?.pos;
                if(used.verified===true||!!after&&Math.hypot(after.x-x,after.y-y)>16){
                  recallCompletedAt=tool('combat_assess',{fields:['tick']}).tick??c.tick;
                  recallLanding=after??null;
                }
              }
              return handled();
            });
            on('action_failed',event=>{
              const failure=navigation_failure(event);
              return failure?skill('recover_navigation',programs.recover_navigation.revision,{...failure,allow_trigger_removal:true}):{retry:false};
            });
            return {registered:true};
            """);
        if (name == "inventory_space") return Template(name,
            "内置背包腾位技能，可直接调用revision=0。input含protected_types、trash_types和drop_types。保留收藏、工具和受保护物品，仅按当前策略回收或丢出，操作前核对物品快照，返回是否实际有空位。保存同名修订可替换实现，调用时取当前revision。",
            """
            const bag=tool('inventory_review');
            if(bag.empty_slots.length) return true;
            for(const item of bag.inventory){
              if(item.favorited||item.pick||item.axe||item.hammer||(input.protected_types??[]).includes(item.type)) continue;
              const expected={type:item.type,prefix:item.prefix,stack:item.stack};
              let result;
              if((input.trash_types??[]).includes(item.type)
                &&(bag.trash.type===0||(input.trash_types??[]).includes(bag.trash.type)))
                result=tool('inventory_trash',{slot:item.slot,expected,expected_trash:bag.trash});
              else if((input.drop_types??[]).includes(item.type)) result=tool('inventory_drop',{slot:item.slot,expected});
              else continue;
              if(!result.error) return tool('inventory_review').empty_slots.length>0;
            }
            return false;
            """);
        if (name == "recover_navigation") return Template(name,
            "内置局部恢复技能，可直接调用revision=0。input含error、destination（实际路线终点）、tool（原动作）、navigation（路线回执）、tile或traps、allow_trigger_removal。核对近身非实心接触伤害物或获准拆除的压力板，使用实际镐子并验证方块变化；retry只在修复验证后返回true。可保存同名实现来处理其他导航失败，调用task_policy reload让运行中的策略加载修订。",
            """
            const contact=input.error==='navigation_contact_escape';
            const targets=contact?(input.tile?[input.tile]:[]):input.traps??[];
            if(!targets.length||!contact&&(input.error!=='navigation_near_trap'||!input.allow_trigger_removal
              ||targets.some(t=>t.kind!=='pressure_plate'))) return {retry:false,reason:'uncovered_failure'};
            const pick=tool('inventory_review').inventory.filter(i=>i.pick>0).sort((a,b)=>b.pick-a.pick)[0];
            if(!pick) return {retry:false,reason:'no_pickaxe'};
            const same=(a,b)=>['x','y','type',...(contact?[]:['frame_x','frame_y'])].every(k=>a[k]===b[k]);
            for(const target of targets){
              const scene=tool('inspect_terrain',{radius:8});
              const observed=(contact?scene.near_body_tiles:scene.trap_tiles).find(t=>same(t,target));
              if(!observed){
                const checked=tool('opportunity_assess',{x:target.x,y:target.y});
                if(checked.ok&&(!checked.target.has_tile||checked.target.tile_type!==target.type)) continue;
                const atTarget=t=>t.x===target.x&&t.y===target.y;
                if(!contact||!checked.ok||!Array.isArray(checked.direct_corridor_solid_cells)
                  ||checked.direct_corridor_solid_cells.some(atTarget)
                  ||!checked.hazards?.some(t=>atTarget(t)&&t.kind==='contact_damage'&&t.tile_type===target.type)
                  ||checked.hazards.some(t=>atTarget(t)&&['falling_block','trap_tile','lava'].includes(t.kind)))
                  return {retry:false,reason:'hazard_evidence_changed'};
              }
              if(contact&&observed&&(!observed.touch_damage||observed.solid||observed.falling))
                return {retry:false,reason:'hazard_evidence_changed'};
              const action={slot:pick.slot,x:target.x,y:target.y,strict:true};
              if(contact) action.duration_ticks=16;
              else if(input.local_only) action.duration_ticks=60;
              const result=tool('use_item',action);
              if(('error' in result&&result.error)||result.outcome==='no_progress') return {retry:false,reason:result.error??result.reason??result.outcome};
              const checked=tool('opportunity_assess',{x:target.x,y:target.y});
              if(!checked.ok||checked.target.has_tile&&checked.target.tile_type===target.type)
                return {retry:false,reason:'hazard_not_removed'};
            }
            return {retry:true,removed:targets.length};
            """);
        if (name == "travel_intent") return Template(name,
            "行进战术意图实验。input含context、destination、instruction、baseline、last_request。后台判断continue/withdraw/cover，nav_intent让原导航在下一次选边读取当前意图；等待时继续原导航。返回request_id供调用者续接。",
            """
            if(!Number.isInteger(input.destination?.x)||!Number.isInteger(input.destination?.y)) return {status:'no_navigation_destination'};
            const c=tool('combat_assess',{radius:25,terrain_radius:8});
            const target=c.targets.find(n=>n.attackable&&n.contact_damage>0&&n.distance_tiles<12);
            if(c.boss_present||!target){tool('nav_intent',{mode:'continue'});return {status:'no_threat',request_id:input.last_request};}
            const state={instruction:input.instruction,destination:input.destination,target:{who:target.who,type:target.type},combat:c,
              coordinates:'Positions and distances are tiles except player.pos/size_pixels and all velocities, which are pixels or pixels per tick.',
              execution:'The existing navigation chooses a physically supported edge using the intent. Attacks continue. Withdrawal ends at 10 tiles separation. Cover tests terrain line of sight; enemy attacks may penetrate terrain.'};
            const r=input.baseline?{status:'ready',request_id:c.tick,input_state:state,result:{answers:{response:{choice:
              target.distance_tiles<6?'withdraw':'continue'}}}}:tool('jev_judge',{channel:'travel_intent',context:input.context,
              interval_ms:1000,max_age_ms:2000,state,questions:{response:{type:'choice',instructions:
                'Which navigation intent best supports state.instruction while handling the current nearby threat? Consider health, enemy movement, attack range and the terrain cells. combat.navigation_options reports the last inspected candidate set at its recorded tick for its target. changes_edge and score_gain describe whether each intent found a better edge; use this feedback when the target matches. Choose continue when the inspected alternatives offer no improvement.',
                criteria:{continue:'Keep following the destination while attacking.',
                  withdraw:'Temporarily increase separation from the selected nearby enemy while attacking; then continue the journey.',
                  cover:'Prefer a reachable edge with terrain across the selected enemy sight line, while continuing toward the destination.'}}}});
            if(r.status==='pending'||r.request_id===input.last_request) return {status:r.status,request_id:input.last_request};
            if(r.status==='failed'){print({decision:'travel_intent',error:r.result.error});return {request_id:r.request_id};}
            const observed=r.input_state.target,choice=r.result.answers.response.choice;
            if(!c.targets.some(n=>n.who===observed.who&&n.type===observed.type&&n.contact_damage>0)) return {request_id:r.request_id,status:'target_changed'};
            const applied=tool('nav_intent',{mode:choice,target:observed.who,destination:input.destination});
            print({decision:'travel_intent',request:r.request_id,choice,model_ms:r.result.elapsed_ms,
              request_age_ms:r.request_age_ms,ready_wait_ms:r.ready_wait_ms,result:applied});
            return {request_id:r.request_id,status:applied.error??'published',result:applied};
            """);
        if (name == "travel_maneuver") return Template(name,
            "赶路移动短策略。input含context、destination、instruction、weapon_order，可传combat/terrain、baseline、last_request、intent、last_forecast。意图保留2秒，匹配最新带共同路线前缀的原生候选；接管时核验人物、地形及分岔期限。比较继续导航、加快穿越、拉开敌距、进入方块遮挡；比较均为相同帧段。pending时继续原动作。返回request_id、intent、last_forecast、applied供调用者续接。",
            """
            const observed=input.combat??tool('combat_assess',{radius:25});
            if(observed.boss_present||!observed.targets.some(n=>n.contact_damage>0)&&!observed.projectiles.length)
              return {status:'no_threat'};
            const memo={request_id:input.last_request,intent:input.intent,last_forecast:input.last_forecast,applied:false};
            const c=tool('combat_assess',{radius:25,forecast:true,route_handoff:true,context:input.context,destination:input.destination}),f=c.forecast;
            if(f.status!=='ready') return {status:f.status,reason:f.reason};
            if(f.prefix_source==='idle_inputs') return {...memo,status:'awaiting_route_inputs'};
            const summarize=m=>{
              const ts=m.exposure.targets;
              const start=ts.length?Math.min(...ts.map(t=>t.start_distance_tiles)):null;
              const end=ts.length?Math.min(...ts.map(t=>t.end_distance_tiles)):null;
              const plans=f.plans.filter(p=>p.movement===m.id&&p.movement_available);
              const usable=plans.some(p=>p.target_checks.some(t=>t.line_or_reach_passed))
                ?plans.filter(p=>p.target_checks.some(t=>t.line_or_reach_passed)):plans;
              const rank=p=>{const i=(input.weapon_order??[]).indexOf(p.weapon_type);return i<0?999:i;};
              const plan=usable.sort((a,b)=>rank(a)-rank(b))[0];
              return {movement:m.id,plan_id:plan?.id,weapon_type:plan?.weapon_type,safe_landing:m.safe_landing,
                comparison_frames:m.comparison_frames,comparison_complete:m.comparison_complete,
                route_progress_tiles:m.route_progress_tiles,nearest_enemy_start_tiles:start,nearest_enemy_end_tiles:end,
                enemy_separation_delta_tiles:start==null?null:end-start,exposure:m.exposure,
                linear_threat_overlap:m.linear_threat_overlap,path_samples_pixels:m.path_samples_pixels};
            };
            const baseline=summarize(f.movements.find(m=>m.id==='follow_route'));
            const candidates=f.movements.filter(m=>m.id!=='follow_route'&&m.safe_landing&&m.comparison_complete)
              .map(summarize).filter(m=>m.plan_id).map(m=>({...m,cover_gain:m.exposure.targets.reduce((n,t)=>{
                const original=baseline.exposure.targets.find(b=>b.who===t.who);
                return n+(original?.end_terrain_line_clear&&!t.end_terrain_line_clear?1:0)
                  -(!original?.end_terrain_line_clear&&t.end_terrain_line_clear?1:0);
              },0)}));
            const best=(list,score)=>list.sort((a,b)=>score(b)-score(a))[0]??null;
            const options={
              advance:best(candidates.filter(m=>m.route_progress_tiles>baseline.route_progress_tiles+0.5),m=>m.route_progress_tiles),
              withdraw:best(candidates.filter(m=>m.nearest_enemy_end_tiles!=null
                &&m.nearest_enemy_end_tiles>baseline.nearest_enemy_end_tiles+0.5),m=>m.nearest_enemy_end_tiles),
              cover:best(candidates.filter(m=>m.cover_gain>0),m=>m.cover_gain*100+m.route_progress_tiles)};
            if(!Object.values(options).some(Boolean)) return {status:'no_better_maneuver',forecast_id:f.id};
            const applyIntent=()=>{
              const intent=memo.intent,choice=intent.choice,plan=options[choice],started=Date.now();
              if(choice!=='continue'&&(!plan||memo.last_forecast===f.id)) return {...memo,status:'awaiting_current_maneuver'};
              let result={outcome:'continue'};
              if(choice!=='continue'){
                const previousForecast=memo.last_forecast;
                memo.last_forecast=f.id;
                result=tool('act',{steps:[{keys:['right'],until:{frames:1}}],
                  combat_candidate:{context:input.context,forecast_id:f.id,plan_id:plan.plan_id}});
                if(result.status==='combat_preparing'){memo.last_forecast=previousForecast;return {...memo,status:result.status};}
              }
              print({decision:'maneuver',request:intent.request,choice,movement:plan?.movement,weapon_type:plan?.weapon_type,
                decision_forecast_id:intent.decision_forecast_id,current_forecast_id:f.id,execution_forecast_id:result.execution_forecast_id,
                model_ms:intent.model_ms,request_age_ms:intent.request_age_ms,ready_wait_ms:intent.ready_wait_ms,
                elapsed_ms:Date.now()-started,action:result.error??result.outcome,error:result.error,reason:result.reason,
                age_frames:result.age_frames,handoff_frames:result.handoff_frames,
                observed:result.observed,expected:result.expected,forecast_abort:result.forecast_abort??null});
              memo.applied=!result.error&&choice!=='continue';
              if(!result.error) memo.intent=null;
              return {...memo,error:result.error};
            };
            if(memo.intent&&Date.now()<=memo.intent.expires&&options[memo.intent.choice]&&memo.last_forecast!==f.id)
              return applyIntent();
            const state={instruction:input.instruction,destination:input.destination,combat:c,terrain:tool('inspect_terrain',{radius:8}),
              sample_tick:f.sample_tick,current_tick:c.tick,forecast_age_frames:f.age_frames,
              sample_player_pixels:f.sample_player,sample_targets:f.sample_targets,sample_projectiles:f.sample_projectiles,
              baseline,options,comparison_scope:f.scope,forecast_id:f.id,handoff_frames:f.handoff_frames,
              coordinates:'Player positions/path samples are pixels; destination and distances are tiles. Velocities are pixels per tick.'};
            delete state.combat.forecast;
            let r;
            if(input.baseline){
              const imminent=baseline.linear_threat_overlap.npc_object_frames+baseline.linear_threat_overlap.projectile_object_frames>0;
              const choice=imminent&&options.cover?'cover':imminent&&options.withdraw?'withdraw':options.advance?'advance':'continue';
              r={status:'ready',request_id:f.id,input_state:state,result:{answers:{response:{choice}}}};
            }else r=tool('jev_judge',{channel:'maneuver',context:input.context,interval_ms:2000,max_age_ms:2000,state,
              questions:{response:{type:'choice',instructions:'Which available short strategy best fits this journey and the observed combat situation?',
                criteria:{continue:'Keep the current navigation and defend while moving.',
                  advance:'Take the available faster progress maneuver, then resume navigation.',
                  withdraw:'Take the available maneuver that increases separation from enemies, then resume navigation.',
                  cover:'Take the available maneuver that puts terrain across more enemy sight lines, then resume navigation. Attack penetration depends on enemy abilities.'}}}});
            if(r.status==='failed'&&r.request_id!==input.last_request){
              print({decision:'maneuver',request:r.request_id,error:r.result.error});
              return {...memo,request_id:r.request_id};
            }
            const fresh=r.status==='ready'&&r.request_id!==input.last_request;
            if(fresh){
              memo.request_id=r.request_id;
              memo.intent={choice:r.result.answers.response.choice,request:r.request_id,expires:Date.now()+2000,
                decision_forecast_id:r.input_state.forecast_id,model_ms:r.result.elapsed_ms,
                request_age_ms:r.request_age_ms,ready_wait_ms:r.ready_wait_ms};
            }
            if(!memo.intent||Date.now()>memo.intent.expires) return {...memo,intent:null,status:r.status};
            return applyIntent();
            """);
        if (name == "tactical_reactions") return Template(name,
            "赶路短策略实验。input含instruction、weapon_order及可选baseline；注册tick/action_failed。Jev后台判断当前阻力：继续赶路、最多48帧处理近处威胁、拆除近身非实心接触伤害物。提供maneuver_skill_revision时，移动交给保存的travel_maneuver技能。复核当前目标后交接，保留原导航；print记录策略、耗时、血量和位移。baseline使用相同动作做规则对照。",
            """
            const context='tactics:'+Date.now(),history=[];
            let used=null,serial=0,maneuver={};
            const scene=()=>{
              const combat=tool('combat_assess',{radius:25,terrain_radius:8}),terrain=combat.terrain;
              delete combat.terrain;
              const obstacle=terrain.near_body_tiles.find(t=>t.touch_damage>0&&!t.solid&&!t.falling
                &&!terrain.trap_tiles.some(h=>h.x===t.x&&h.y===t.y));
              const bounds=terrain.player_bounds;
              const grounded=combat.player.velocity.y===0&&terrain.near_body_tiles.some(t=>t.solid
                &&t.y===bounds.bottom+1&&t.x>=bounds.left&&t.x<=bounds.right);
              const threats=combat.targets.filter(n=>n.attackable&&n.contact_damage>0&&n.distance_tiles<=8
                &&n.weapons.some(w=>w.has_ammo&&w.mana_available&&w.line_or_reach_passed));
              return {combat,terrain,obstacle,grounded,threats};
            };
            const run=event=>{
              const destination=event.execution?.tool==='nav_to'?event.execution.args:event.tool==='nav_to'?event.args:null;
              if(!destination) return {handled:true};
              const before=scene();
              if(before.combat.boss_present) return {handled:true};
              if(input.intent_skill_revision!=null&&!before.obstacle){
                const currentContext=context+':'+destination.x+':'+destination.y;
                if(maneuver.context!==currentContext) maneuver={context:currentContext};
                const r=skill('travel_intent',input.intent_skill_revision,{context:currentContext,destination,
                  instruction:input.instruction,baseline:input.baseline,last_request:maneuver.request_id});
                maneuver={...r,context:currentContext};
                return {handled:true};
              }
              if(input.maneuver_skill_revision!=null&&!before.obstacle){
                const currentContext=context+':'+destination.x+':'+destination.y;
                if(maneuver.context!==currentContext) maneuver={context:currentContext};
                const r=skill('travel_maneuver',input.maneuver_skill_revision,{context:currentContext,
                  destination,instruction:input.instruction,weapon_order:input.weapon_order,baseline:input.baseline,
                  combat:{boss_present:before.combat.boss_present,targets:before.combat.targets.map(n=>({contact_damage:n.contact_damage})),
                    projectiles:before.combat.projectiles.map(p=>({damage:p.damage}))},last_request:maneuver.request_id,
                  intent:maneuver.intent,last_forecast:maneuver.last_forecast});
                if(r.request_id!=null) maneuver={...r,context:currentContext};
                return {handled:true};
              }
              if(!before.obstacle&&!before.threats.length) return {handled:true};
              const state={instruction:input.instruction,destination,combat:before.combat,terrain:before.terrain,
                coordinates:'player pos/size and all velocities: pixels or pixels per tick; destination, terrain and enemy/projectile x/y: tiles (16 pixels each)',
                available:{none:true,nearby_enemy:before.grounded&&before.threats.length>0,contact_terrain:!!before.obstacle},
                enemy:before.threats[0]??null,obstacle:before.obstacle??null,history};
              let r;
              if(input.baseline) r={status:'ready',request_id:++serial,input_state:state,result:{answers:{response:{choice:
                state.available.contact_terrain?'contact_terrain':state.available.nearby_enemy?'nearby_enemy':'none'}}}};
              else r=tool('jev_judge',{channel:'tactics',context:context+':'+destination.x+':'+destination.y,
                interval_ms:2000,max_age_ms:2000,state,questions:{response:{type:'choice',instructions:
                  'Which available nearby constraint most interferes with carrying out state.instruction and reaching the destination? Consider the cost of interrupting travel and the recent outcomes. Attacks continue during travel. An enemy intervention lasts at most 48 ticks, then travel resumes.',
                  criteria:{none:'Continue travelling while defending.',nearby_enemy:'Briefly address the observed nearby reachable enemy from supported ground, with existing attack and evasion controls.',
                    contact_terrain:'Remove the observed nearby non-solid contact-damage obstacle, then continue travelling.'}}}});
              if(r.status==='pending'||r.request_id===used) return {handled:true};
              used=r.request_id;
              const started=Date.now(),choice=r.result?.answers?.response?.choice;
              const record={decision:'tactics',request:r.request_id,choice,request_age_ms:r.request_age_ms,
                model_ms:r.result?.elapsed_ms,ready_wait_ms:r.ready_wait_ms,hp_before:before.combat.player.hp};
              let result={outcome:'continue'},retry=false;
              if(r.status==='failed') result={error:r.result.error};
              else if(choice==='contact_terrain'){
                const observed=r.input_state.obstacle,current=scene().obstacle;
                if(!observed||!current||['x','y','type'].some(k=>observed[k]!==current[k])) result={error:'obstacle_changed'};
                else {
                  const pick=tool('inventory_review').inventory.filter(w=>w.pick>0).sort((a,b)=>b.pick-a.pick)[0];
                  result=pick?tool('use_item',{slot:pick.slot,x:current.x,y:current.y,strict:true,duration_ticks:16}):{error:'no_pickaxe'};
                  if(pick&&!result.error){
                    const checked=tool('opportunity_assess',{x:current.x,y:current.y});
                    result=checked.ok&&(!checked.target.has_tile||checked.target.tile_type!==current.type)
                      ?{...result,outcome:'removed'}:{...result,error:'contact_not_removed'};
                  }
                  retry=result.outcome==='removed'&&!result.error;
                }
              }else if(choice==='nearby_enemy'){
                const current=scene(),enemy=current.threats.find(n=>n.who===r.input_state.enemy?.who);
                if(!current.grounded||!enemy) result={error:'enemy_or_support_changed'};
                else {
                  const weapons=enemy.weapons.filter(w=>w.has_ammo&&w.mana_available&&w.line_or_reach_passed);
                  const weapon=(input.weapon_order??[]).map(type=>weapons.find(w=>w.type===type)).find(Boolean)??weapons[0];
                  result=tool('set_combat',{weapon_type:weapon.type});
                  for(let i=0;i<3&&!result.error;i++){
                    const now=scene();
                    if(!now.grounded||!now.threats.some(n=>n.who===enemy.who)) break;
                    result=tool('act',{steps:[{keys:[],until:{frames:16}}]});
                  }
                }
              }
              const after=tool('combat_assess',{radius:25});
              Object.assign(record,{elapsed_ms:Date.now()-started,outcome:result.outcome,error:result.error,
                hp_after:after.player.hp,dx_pixels:after.player.pos.x-before.combat.player.pos.x,
                dy_pixels:after.player.pos.y-before.combat.player.pos.y,retry});
              print(record);history.push(record);if(history.length>4) history.shift();
              return {handled:true,retry};
            };
            on('tick',run);
            on('action_failed',event=>{
              if(event.tool!=='nav_to') return {handled:false};
              if(event.result.error==='navigation_contact_escape') return run(event);
              const traps=event.result.trap_tiles;
              if(event.result.error!=='navigation_near_trap'||!input.allow_trigger_removal
                ||!traps?.length||traps.some(t=>t.kind!=='pressure_plate')) return {handled:false};
              const same=(a,b)=>['x','y','type','frame_x','frame_y'].every(k=>a[k]===b[k]);
              const pick=tool('inventory_review').inventory.filter(w=>w.pick>0).sort((a,b)=>b.pick-a.pick)[0];
              if(!pick) return {handled:false};
              for(const trap of traps){
                if(!tool('inspect_terrain').trap_tiles.some(t=>same(t,trap))) return {handled:false};
                const r=tool('use_item',{slot:pick.slot,x:trap.x,y:trap.y,strict:true});
                if(r.outcome!=='removed'||tool('inspect_terrain').trap_tiles.some(t=>same(t,trap))) return {handled:false};
              }
              return {handled:true,retry:true};
            });
            return {registered:true};
            """);
        if (name == "joint_combat") return Template(name,
            "内置即时防护决策，可直接调用revision=0；joint_reactions传combat_skill_revision。input含context、destination、instruction、last_request及interval_ms/max_age_ms；allow_cover:false可关闭施工候选。返回的intent可传入下一次调用，在原判断有效期内按当前物理候选续接；新判断、失效或拒绝时更新或清除。Jev结合状态返回threat和priority_threat，并联合选择移动、武器或掩护。移动后台推演，掩护给出材料、格子和耗时，推演准备期间也可施工。放完逐格验证，当前动作保留掩护并在结束时释放保护。返回request_id、applied、choice和cover供去重及观察。",
            """
            const c=tool('combat_assess',{radius:25,terrain_radius:8,forecast:true,context:input.context,destination:input.destination});
            const p=c.player;
            const recentHit=c.recent_damage?.kind==='hurt'&&c.tick-c.recent_damage.tick<=120
              ?c.recent_damage.damage??0:0;
            const nearbyHit=Math.max(0,...(c.targets??[]).filter(n=>n.distance_tiles<=4).map(n=>n.estimated_contact_damage??n.contact_damage??0));
            const immediateHit=Math.max(recentHit,nearbyHit,c.fall_forecast?.damage??0);
            if(p&&!p.dead&&!c.boss_present&&immediateHit>0&&p.hp<=2*immediateHit){
              const s=tool('get_state',{fields:['player','healing_items']});
              if(s.player.potion_delay_ticks===0&&s.healing_items?.length){
                const healed=tool('game_input',{action:'quick_heal'});
                if(healed.health_delta>0){
                  print({survival:'quick_heal',hp_before:p.hp,healed:healed.health_delta,immediate_hit:immediateHit});
                  return {status:'healed',applied:true};
                }
              }
            }
            const intercept=input.allow_cover===false||c.boss_present?null:c.cover_candidates?.find(cover=>
              cover.cost===1&&cover.action&&cover.cover_geometry?.incoming_shots?.length);
            if(intercept){
              const built=tool('place_at',intercept.action);
              const cell=built.cells?.[0];
              if(built.ok&&cell?.verified&&cell.world?.[0]===intercept.action.x&&cell.world?.[1]===intercept.action.y)
                return {status:'projectile_cover',applied:true,choice:intercept.id,cover:intercept.id};
            }
            const f=c.forecast;
            const movements=(f.movements??[]).map(({engine_ms,roundtrip_ms,queue_ms,...m})=>m);
            const baseline=movements.find(m=>m.id==='follow_route');
            const coastFallback=f.prefix_source==='released_input_fallback';
            const terrainTargets=new Set(c.targets.filter(n=>n.contact_damage>0&&!n.ignores_tiles).map(n=>n.who));
            const coverChange=m=>{
              const gained=[],lost=[];
              for(const t of m?.exposure?.targets??[]){
                if(!terrainTargets.has(t.who))continue;
                const original=baseline?.exposure?.targets?.find(b=>b.who===t.who);
                if(original?.end_terrain_line_clear===true&&t.end_terrain_line_clear===false)gained.push(t.who);
                if(original?.end_terrain_line_clear===false&&t.end_terrain_line_clear===true)lost.push(t.who);
              }
              return {gained,lost};
            };
            const overlap=m=>(m.linear_threat_overlap?.npc_object_frames??0)+(m.linear_threat_overlap?.projectile_object_frames??0);
            const usefulMove=movement=>{
              const m=movements.find(candidate=>candidate.id===movement);
              if(!baseline?.comparison_complete||!m?.comparison_complete||m.safe_landing!==true||m.lethal_contact||m.damage>baseline.damage
                ||m.hurt_events.length>baseline.hurt_events.length)return false;
              if(coastFallback||baseline.lethal_contact)return true;
              const cover=coverChange(m);
              return m.damage<baseline.damage||m.hurt_events.length<baseline.hurt_events.length||overlap(baseline)-overlap(m)>=2
                ||cover.gained.length>cover.lost.length
                ||f.prefix_source!=='idle_inputs'&&m.route_progress_tiles-baseline.route_progress_tiles>=1.5;
            };
            const plans=f.status==='ready'?f.plans.filter(p=>p.movement==='follow_route'||usefulMove(p.movement)):[];
            const move=(plan,forecast)=>tool('act',{steps:[{keys:['right'],until:{frames:1}}],combat_candidate:{
              context:input.context,forecast_id:forecast,plan_id:plan.id}});
            const recheck=error=>['combat_candidate_changed','combat_candidate_expired','combat_handoff_window_closed'].includes(error);
            if(!c.boss_present&&!coastFallback&&baseline?.comparison_complete&&(baseline.damage>=c.player.hp||baseline.lethal_contact)){
              const escape=plans.filter(p=>p.movement!=='follow_route').map(p=>({plan:p,
                damage:movements.find(m=>m.id===p.movement).damage}))
                .filter(p=>p.damage<c.player.hp)
                .sort((a,b)=>a.damage-b.damage||Number(b.plan.weapon_type>0)-Number(a.plan.weapon_type>0))[0];
              if(escape){
                const applied=move(escape.plan,f.id);
                print({survival:'avoid_lethal_route',choice:escape.plan.id,hp:c.player.hp,
                  route_damage:baseline.damage,lethal_contact:baseline.lethal_contact,escape_damage:escape.damage,
                  result:applied.error??applied.outcome??applied.status});
                if(!applied.error)return {status:applied.status,applied:applied.status!=='combat_preparing',intent:null};
              }
            }
            const coverOptions=input.allow_cover===false?[]:c.cover_candidates??[];
            const threatsPassThroughCover=c.targets.some(n=>n.ignores_tiles&&n.contact_damage>0)
              &&!c.targets.some(n=>!n.ignores_tiles&&n.contact_damage>0||n.ranged_attack)
              &&!c.projectiles.some(shot=>shot.tile_collision!==false);
            const recovery=input.recover_in_shelter&&coverOptions.some(cover=>cover.kind==='shelter')
              ?tool('get_state',{fields:['healing_items']}).healing_items??[]:null;
            const pick=recovery?.length&&p.potion_delay_ticks===0&&p.hp<p.max_hp
              ?tool('inventory_review').inventory.find(item=>item.pick>0):null;
            const prior=input.intent&&input.intent.context===input.context&&Date.now()<input.intent.expires?input.intent:null;
            const liveTrap=t=>!threatsPassThroughCover&&coverOptions.find(p=>p.kind==='trap'&&p.target===t.target
              &&p.target_type===t.target_type&&p.item===t.item);
            const build=cover=>skill('build_combat_enclosure',0,{cover,scene:{player:c.player,targets:c.targets.map(({weapons,...n})=>n)},
              destination:input.destination,pick,recover_in_shelter:input.recover_in_shelter},cover.id);
            const covers=coverOptions.filter(cover=>!input.recover_in_shelter||cover.kind!=='shelter'||pick&&cover.exits?.length)
              .slice(0,Math.max(0,63-plans.length));
            const baselineAction=coastFallback
              ?'Simulate known inputs followed by release; actual navigation is unknown.'
              :f.prefix_source==='idle_inputs'
              ?'No movement input; keep or change weapon.'
              :'Keep sampled movement.';
            if(c.boss_present) return {status:'boss_control'};
            if(plans.length+covers.length<1)return {status:f.status,reason:f.reason,intent:prior?.trap?prior:null};
            if(!c.targets.length&&!c.projectiles.length&&(c.fall_forecast?.damage??0)<=0) return {status:'no_threat'};
            const criteria={...(plans.length+covers.length<2||!plans.length?{keep_current:baselineAction}:{}),
              ...Object.fromEntries(plans.map(p=>[p.id,{movement:p.movement,weapon_type:p.weapon_type,
                terrain_cover:coverChange(movements.find(m=>m.id===p.movement)),
                ...(p.movement==='follow_route'?{effect:baselineAction}:{})}])),
              ...Object.fromEntries(covers.map(p=>[p.id,p.kind==='shelter'?'Close a shelter around the player.':
                p.kind==='trap'?'Enclose the indicated grounded enemy.':'Build the barrier listed in state.covers.']))};
            const weapons=[...new Map(c.targets.flatMap(n=>n.weapons).map(
              ({line_or_reach_passed,estimated_damage_after_defense,estimated_damage_per_second,...w})=>[w.type,w])).values()];
            const threats={none:'No enemy is a material threat right now.',
              ...Object.fromEntries(c.targets.filter(n=>n.who!=null).map(n=>['npc_'+n.who,n.name??'Observed hostile NPC']))};
            if(c.projectiles.length)threats.projectiles='Incoming shots are the most urgent threat; their source may be unknown.';
            const request={channel:'combat',context:input.context,interval_ms:input.interval_ms??750,
              max_age_ms:input.max_age_ms??2000,state:{instruction:input.instruction??'',destination:input.destination,execution:input.execution,
                current_tick:c.tick,current_player_pixels:c.player,targets:c.targets.map(({weapons,...n})=>n),projectiles:c.projectiles,
                weapons,recent_damage:c.recent_damage,terrain:c.terrain,fall_forecast:c.fall_forecast,
                forecast_id:f.id,sample_tick:f.sample_tick,age_frames:f.age_frames,sample_player_pixels:f.sample_player,
                comparison_frames:f.comparison_frames,
                scope:f.scope,known_route_frames:f.known_route_frames,prefix_source:f.prefix_source,walk_intent:f.walk_intent,
                control_contract:{movement_intention_max_age_ms:input.max_age_ms??2000,fresh_physics_before_each_execution:true},
                movements:movements.map(({path_samples_pixels,target_distances_tiles,exposure,linear_threat_overlap,...m})=>({
                  ...m,overlap_frames:overlap({linear_threat_overlap}),
                  end_distance_tiles:Object.fromEntries((exposure?.targets??[]).map(t=>[t.who,t.end_distance_tiles]))})),
                plans,covers,healing_items:recovery,threats_pass_through_cover:threatsPassThroughCover},
              questions:{response:{type:'choice',instructions:
                'Advance safely. Compare HP, recovery, weapon reach and terrain. Movement damage excludes enemies; lethal_contact uses hitboxes and velocity. Compare cover readiness, wall_contact_ticks and gaps. Wall-passing foes ignore cover. Trap only contained foes. Targets use who; weapon 0 is automatic.',criteria},
                threat:{type:'choice',instructions:
                  'Rate danger if current inputs continue. Consider healing, exposure, time to kill, estimated contact/projectile damage, attacks before firing, repeated hits and poison.',
                  criteria:{low:'Little health or time at risk.',elevated:'Meaningful damage or disruption.',
                    high:'Major HP loss or progress impeded.',critical:'Likely lethal before recovery.'}},
                ...(Object.keys(threats).length>1?{priority_threat:{type:'choice',
                  instructions:'Pick the main threat using cover, repeat hits, mobility and time to kill.',criteria:threats}}:{}),
                attention:{type:'choice',instructions:
                  'Can current gear and controls advance? Review runs in parallel.',
                  criteria:{continue:'Keep current approach.',
                    ranged_weapon:'Obtain a usable ranged weapon and ammo.',
                    equipment:'Improve or equip gear or supplies.',
                    terrain:'Change terrain or approach.'}}}};
            const payloadLength=value=>__gameJsonLength(JSON.stringify(value));
            const payload={model:'jev-latest',state:request.state,questions:request.questions};
            let length=payloadLength(payload);
            while(covers.length&&length>23000){
              const removed=covers.pop();
              length-=payloadLength(removed)+payloadLength({[removed.id]:criteria[removed.id]});
              delete criteria[removed.id];
            }
            if(Object.keys(criteria).length<2)return {status:'no_available_combat_choice',intent:prior?.trap?prior:null};
            const r=tool('jev_judge',request);
            const failed=r.status==='failed';
            if(failed&&r.request_id!==input.last_request)
              print({decision:'combat',request:r.request_id,error:r.result.error,model_ms:r.result.elapsed_ms});
            if(failed||r.status==='pending'||r.status==='ready'&&r.request_id===input.last_request){
              const request=failed?r.request_id:input.last_request;
              if(prior?.trap&&c.targets.some(n=>n.who===prior.trap.target&&n.type===prior.trap.target_type)){
                const cover=liveTrap(prior.trap);
                const a=cover?build(cover):{error:'enclosure_occupant_moved'};
                if(cover)print({decision:'combat',request,choice:cover.id,retained:true,action:a.error??a.outcome});
                return {...a,request_id:request,choice:prior.choice,cover:cover?.id,cover_kind:cover?.kind,
                  applied:!a.error,intent:a.error==='enclosure_occupant_moved'?prior:null};
              }
              const continued=prior?plans.find(p=>p.id===prior.choice&&p.movement!=='follow_route'&&p.movement_available):null;
              if(!continued)return {status:r.status,intent:null,...(failed?{request_id:request,error:r.result.error}:{})};
              const applied=move(continued,f.id);
              if(applied.status==='combat_preparing')return {status:applied.status,request_id:request,intent:prior,applied:false};
              print({decision:'combat',request,choice:continued.id,retained:true,status:r.status,
                action:applied.error??applied.outcome,execution_forecast_id:applied.execution_forecast_id});
              return {status:r.status,request_id:request,choice:continued.id,retained:true,
                applied:!applied.error,error:applied.error??null,intent:applied.error&&!recheck(applied.error)?null:prior};
            }
            const threat=r.result.answers.threat?.choice;
            const priorityThreat=r.result.answers.priority_threat?.choice;
            const record={decision:'combat',request:r.request_id,request_age_ms:r.request_age_ms,ready_wait_ms:r.ready_wait_ms,model_ms:r.result.elapsed_ms,threat,priority_threat:priorityThreat};
            const choice=r.result.answers.response.choice;
            const chosenCover=r.input_state.covers?.find(p=>p.id===choice);
            const trap=chosenCover?.kind==='trap'?chosenCover:null;
            const cover=trap?liveTrap(trap):chosenCover&&coverOptions.find(p=>p.id===choice);
            const plan=r.input_state.plans.find(p=>p.id===choice);
            const intent=trap||plan?.movement_available&&plan.movement!=='follow_route'?{
              context:input.context,choice,trap:trap&&{target:trap.target,target_type:trap.target_type,item:trap.item},
              expires:Date.now()+Math.max(0,(input.max_age_ms??2000)-(r.request_age_ms??0))}:null;
            const attention=r.result.answers.attention?.choice;
            const agentReview=attention&&attention!=='continue'?{
              key:attention+':'+(attention!=='terrain'?weapons.map(w=>w.type+':'+w.has_ammo).sort().join(',')
                :input.context+':'+c.targets.map(n=>n.who+':'+n.type).join(',')),
              reason:attention==='ranged_weapon'?'Prepare a practical ranged attack and usable ammunition':'Decision model requests '+attention+' preparation',
              evidence:{choice:attention,request_id:r.request_id,instruction:input.instruction,tick:c.tick,player:c.player,
                weapons:weapons.map(({type,name,damage,has_ammo,mana_available})=>({type,name,damage,has_ammo,mana_available})),
                targets:c.targets.map(({who,type,name,hp,contact_damage,distance_tiles})=>({who,type,name,hp,contact_damage,distance_tiles})),
                terrain:c.terrain?{origin:c.terrain.origin,rows:c.terrain.rows,legend:c.terrain.legend,player_bounds:c.terrain.player_bounds}:null,
                selected_plan:plan,model_ms:r.result.elapsed_ms}}:null;
            let applied;
            if(cover&&threatsPassThroughCover) applied={error:'current_threats_pass_through_cover'};
            else if(cover?.cells) applied=build(cover);
            else if(cover){
              const built=tool('place_at',cover.action);
              const verified=built.ok===true&&built.placed===cover.cost&&built.cells?.length===cover.cost
                &&built.cells.every((cell,i)=>cell.verified===true&&cell.world?.[0]===cover.action.x
                  &&cell.world?.[1]===cover.action.y+i*cover.action.step_y);
              applied=verified?{outcome:'cover_built',protections:built.cells.map(c=>c.mining_protection).filter(Boolean)}
                :{error:built.error??'cover_not_verified',reason:built.outcome};
            }
            else if(chosenCover) applied={error:trap?'enclosure_occupant_moved':'cover_candidate_changed'};
            else if(choice==='keep_current') applied={};
            else if(!plan?.movement_available) applied={error:'landing_unresolved'};
            else if(!plans.some(p=>p.id===choice&&p.movement_available)) applied={error:'combat_candidate_changed'};
            else if(plan.movement==='follow_route') applied=plan.weapon_type>0
              &&(!c.preferred_weapon_type||c.contextual_weapon)?tool('set_combat',{weapon_type:plan.weapon_type,contextual_weapon:true}):{};
            else applied=move(plan,r.input_state.forecast_id);
            if(applied.status==='combat_preparing')return {status:applied.status,request_id:r.request_id,intent,applied:false,agent_review:agentReview};
            print({...record,choice:r.result.answers.response.choice,action:applied.error??applied.outcome??'follow_route',applied:!applied.error,
              reason:applied.reason,decision_forecast_id:applied.decision_forecast_id,execution_forecast_id:applied.execution_forecast_id});
            return {request_id:r.request_id,applied:!applied.error,choice,cover:cover?.id,cover_kind:cover?.kind,
              placed:applied.placed,opened:applied.opened,healed:applied.healed,outcome:applied.outcome,threat,priority_threat:priorityThreat,
              weapon_type:plan?.weapon_type,error:applied.error??null,intent:trap
                ?applied.error==='enclosure_occupant_moved'?intent:null:applied.error&&!recheck(applied.error)?null:intent,
              agent_review:attention==='terrain'&&(applied.outcome==='cover_built'||chosenCover?.kind==='trap'
                &&['enclosure_occupant_moved','enclosure_occupant_escaped'].includes(applied.error))?null:agentReview};
            """);
        if (name == "build_combat_enclosure") return Template(name,
            "Execute a sampled enclosure, verify its occupant and placed cells, and optionally heal and open its reserved exit. Call with cover, scene, destination and an optional pick slot for recovery.",
            """
            const {cover,scene:c,pick}=input;
            if(!cover?.cells||!cover.bounds||!c?.player)return {error:"missing_enclosure_plan"};
            let applied;
            const autoRecovery=input.recover_in_shelter&&cover.kind==='shelter';
            const exit=autoRecovery&&(cover.exits?.find(e=>e.direction===Math.sign(input.destination?.x-(c.player.pos.x/16)))??cover.exits?.[0]);
            const inside=scene=>{
              const [left,top,right,bottom]=cover.bounds;
              const enemy=cover.kind==='trap'?scene.targets.find(n=>n.who===cover.target&&n.type===cover.target_type):null;
              const player=scene.player;
              const actor=cover.kind==='trap'?enemy&&{x:enemy.x-enemy.width_tiles/2,y:enemy.y-enemy.height_tiles/2,
                w:enemy.width_tiles,h:enemy.height_tiles}:player&&{x:player.pos.x/16,y:player.pos.y/16,
                w:player.size_pixels.width/16,h:player.size_pixels.height/16};
              return actor&&actor.x>=left+1&&actor.x+actor.w<=right&&actor.y>=top+1&&actor.y+actor.h<=bottom;
            };
            if(autoRecovery&&(!pick||!exit)) applied={error:'shelter_recovery_unavailable'};
            else if(!inside(c)) applied={error:'enclosure_occupant_moved'};
            else{
              const placed=[];
              for(const [x,y] of cover.cells){
                const opening=exit?.cells.some(([ex,ey])=>ex===x&&ey===y);
                const built=tool('place_at',{item:cover.item,x,y,n:1,preserve_for_action:!opening,local:true,combat_cover:true});
                const cell=built.cells?.[0];
                if(!built.ok||built.placed!==1||!cell?.verified||cell.world?.[0]!==x||cell.world?.[1]!==y){
                  applied={error:built.error??'cover_not_verified',reason:built.outcome};
                  break;
                }
                placed.push([x,y]);
              }
              if(!applied)applied=inside(tool('combat_assess',{radius:25}))
                ?{outcome:'cover_built'}:{error:'enclosure_occupant_escaped'};
              if(autoRecovery){
                if(applied.outcome==='cover_built') applied.healed=tool('game_input',{action:'quick_heal'}).health_delta??0;
                const opened=[];
                for(const [x,y] of exit.cells.filter(([ex,ey])=>placed.some(([px,py])=>px===ex&&py===ey))){
                  const read=()=>tool('block_region',{x,y,width:1,height:1});
                  const before=read();
                  if(!before.ok||before.cells?.[0]&&before.cells[0].type!==cover.tile_type){
                    applied.error='shelter_exit_changed';break;
                  }
                  if(!before.cells?.length)continue;
                  const used=tool('use_item',{slot:pick.slot,x,y,strict:true,duration_ticks:30});
                  const after=read();
                  if(!after.ok||after.cells?.length) {applied.error=used.error??'shelter_exit_blocked';break;}
                  opened.push([x,y]);
                }
                applied.opened=opened;
              }
              applied.placed=placed;
            }
            return applied;
            """);
        if (name == "review_goal_progress") return Template(name,
            "Compare the active approach with alternatives using measured goal progress and failures.",
            """
            const {goal,player,prior,execution}=input;
            const s=tool('get_state',{fields:['task_plan','inventory_slots','equipment_slots','recovery','execution_continuity']});
            const plan=s.task_plan;
            const next={id:prior.id,last:prior.last,pending:false};
            if(plan?.status!=='active')return next;
            const continuity=s.execution_continuity;
            const stalled=execution.tool==='idle'&&continuity?.reason==='no_executable_action'&&continuity.before_first_action===false;
            const ready=(plan.ready_steps??[]).filter(id=>id!==plan.current_step);
            const failures=s.recovery?.failure_history?.slice(-3)??[];
            const criteria={
              switch_approach:'Revise the current step to use a different entry, source, foothold or equipment plan.',
              review:'The current evidence needs a strategic decision before selecting a successor.'};
            if(!stalled)criteria.continue='Continue the executable action if its measured progress justifies the remaining time and risk.';
            if(ready.length)criteria.advance_ready_step='Advance one of the listed ready steps while this approach is blocked.';
            const facts={objective:goal.objective,elapsed_seconds:goal.elapsed_seconds,previous_review_request:prior.last,
              coordinates:'Player pos uses world pixels. Position conditions and navigation x/y use world tiles (16 pixels). x increases right and y down.',
              plan_revision:plan.revision,progress_revision:plan.progress_revision,current_step:plan.current_step,
              player,execution,continuity,ready_steps:ready,failures,latest_failure:s.recovery?.latest,
              steps:plan.steps.map(({id,description,status,conditions,best_actual})=>({id,description,status,conditions,best_actual})),
              inventory:s.inventory_slots.filter(i=>i.type>0).map(({type,name,stack})=>({type,name,stack})),
              equipment:s.equipment_slots.filter(i=>i.slot<10&&i.type>0).map(({type,name,slot})=>({type,name,slot}))};
            const r=tool('jev_judge',{channel:'task_progress',context:'task-progress',interval_ms:10000,max_age_ms:30000,
              state:facts,questions:{response:{type:'choice',instructions:
                'Compare time and risk remaining to finish the objective. Arrival, motion and tool completion are only progress when they improve the observed goal, position, access or inventory. Avoid retrying the same failed approach without changed conditions.',
                criteria}}});
            next.pending=r.in_flight??(r.status==='pending');
            if(r.status!=='ready'||r.request_id===prior.id)return next;
            next.id=r.request_id;
            const choice=r.result.answers.response.choice, sample=r.input_state;
            print({decision:'task_progress',request:r.request_id,choice,elapsed_seconds:sample.elapsed_seconds,model_ms:r.result.elapsed_ms});
            if(choice==='continue'||!Object.hasOwn(criteria,choice)||sample.plan_revision!==plan.revision
              ||sample.progress_revision!==plan.progress_revision||sample.current_step!==plan.current_step
              ||sample.continuity?.started_tick!==continuity?.started_tick)return next;
            next.last={elapsed_seconds:goal.elapsed_seconds,current_step:plan.current_step,plan_revision:plan.revision};
            const evidence={choice,...sample};
            if(JSON.stringify(evidence).length>7200){delete evidence.inventory;delete evidence.equipment;}
            if(JSON.stringify(evidence).length>7200){delete evidence.failures;delete evidence.steps;}
            const position=sample.latest_failure?.evidence?.candidate??sample.latest_failure?.evidence?.survey_origin;
            const key=['task-progress',plan.current_step,plan.revision,plan.progress_revision,choice,continuity?.started_tick,
              sample.latest_failure?.tool,position?.x,position?.y].join(':');
            next.review={key,reason:'Reassess the approach using observed progress, alternatives and remaining risk.',evidence};
            return next;
            """);
        if (name == "opportunity_decision") return Template(name,
            "Evaluate a detected travel opportunity in the background. Task drops trade travel time and survivable damage for progress, and can be retained while threats pass.",
            """
            const {scene,opportunity,assessment,config,context,last,loot,primary}=input;
            const {player,targets,projectiles,fall_forecast}=scene.combat;
            const threat=loot?JSON.stringify([projectiles.map(p=>p.type).sort(),targets.map(n=>n.who).sort(),
              primary,scene.destination?.x,scene.destination?.y,player.max_hp,
              projectiles.some(p=>p.damage>=player.hp)||targets.some(n=>n.contact_damage>=player.hp)]):null;
            if(loot&&opportunity.deferred===threat) return {};
            let decisionState;
            const choice={type:'choice',instructions:'Is this opportunity worth collecting on this journey, given the resource goals, route and threats?',
              criteria:{take:'Collect this opportunity within the approach budget, then resume.',pass:'Continue the journey and release this opportunity.'}};
            const questions={response:choice};
            if(opportunity.chest){
              choice.instructions='Open an unopened chest by default when it is safe and on the route or a quick detour. Unknown contents can materially accelerate early progression, especially with weak gear. Compare the observed route cost, extra travel, danger, inventory room and urgency of the current objective. Skip when the time or risk outweighs the likely gain.';
              choice.criteria={
                take_low_cost:'Open it. Very little extra travel or work.',
                take_useful_loot:'Open it. Potential loot can accelerate the current progression.',
                pass_detour_cost:'Skip it. Extra travel, obstacles or current urgency outweigh the likely gain.',
                pass_unsafe_approach:'Skip it. The available approach is dangerous.',
                pass_low_value:'Skip it. The likely benefit is low for the current loadout or bag.'};
            }
            if(loot){
              const facts=tool('get_state',{fields:['player','buffs','healing_items']});
              const enemies=targets.map(({weapons,...enemy})=>({...enemy,weapons:weapons.filter(w=>w.has_ammo&&w.mana_available)
                .sort((a,b)=>b.estimated_damage_per_second-a.estimated_damage_per_second).slice(0,2)}));
              decisionState={instruction:scene.instruction,destination:scene.destination,primary_tool:primary,opportunity,assessment,risk_revision:threat,
                remaining:opportunity.resource.count-(opportunity.point.inventory_count??0),
                player:{...player,defense:facts.player?.defense,potion_delay_ticks:facts.player?.potion_delay_ticks,
                  buffs:facts.buffs,healing_items:facts.healing_items},enemies,projectiles,fall_forecast,
                units:'Positions in tiles, velocities in tiles per second. Projectile damage is raw before mitigation. Detour distance is straight-line geometry.'};
              choice.instructions='Choose the best immediate action. A needed item is worth a reasonable detour and survivable damage. Consider recovery and death costs. If the primary tool is idle, there is no ongoing action to protect. A separate question decides whether to retain the item.';
              choice.criteria.take='Collect the item now, then resume the primary route.';
              choice.criteria.pass='Keep executing the primary action if active. Otherwise stay available for other work.';
              questions.lethal_now={type:'noul',instructions:'Would collecting now expose this player to a credible lethal hit or sequence before they could retreat or heal? Consider health, mitigation, observed threats and terrain.'};
              questions.worth_returning={type:'noul',instructions:'Should the player keep this needed item as a pending pickup if they continue the primary action now? Evaluate its value and return effort after current shots pass or health improves. A temporary danger alone does not make the item disposable.'};
            } else {
              const bag=opportunity.chest?tool('inventory_review',{}):null;
              decisionState={...scene,opportunity,assessment,resources:config.resources,
                collection_budget:config.max_detour_tiles==null?undefined:
                  {approach_tiles:config.max_detour_tiles,extra_distance_tiles:config.max_detour_tiles},
                inventory:tool('get_state',{fields:['inventory_counts']}).inventory_counts,
                ...(bag?{free_slots:bag.empty_slots?.length,equipment:tool('equipment_list',{})}:{})};
            }
            const r=tool('jev_judge',{channel:'opportunity',context,state:decisionState,questions,
              interval_ms:config.decision_interval_ms??750,max_age_ms:config.decision_max_age_ms??2000});
            if(r.status==='pending'||r.request_id===last) return {};
            if(r.status==='failed'){
              print({decision:'opportunity',request:r.request_id,error:r.result.error});
              return {request:r.request_id,unavailable:true};
            }
            const response=r.result.answers.response.choice;
            const [action,...reason]=response.split('_');
            const lethal=r.result.answers.lethal_now?.noul;
            const worthReturning=r.result.answers.worth_returning?.noul;
            const sampledRisk=r.input_state?.risk_revision;
            if(loot&&sampledRisk!=null&&sampledRisk!==threat){
              print({decision:'opportunity',request:r.request_id,choice:action,worth_returning:worthReturning,action:'refresh_risk'});
              return {request:r.request_id,deferred:worthReturning>.5?sampledRisk:undefined};
            }
            const readyToReturn=loot===true&&primary==='idle'&&opportunity.deferred!=null&&worthReturning>.5;
            const take=(action==='take'||readyToReturn)&&!(lethal>.5);
            const defer=!take&&worthReturning>.5;
            if(opportunity.chest&&(!take||config.max_detour_tiles==null||assessment.approach_direct_distance<=config.max_detour_tiles))
              print({decision:'chest',x:opportunity.point.x,y:opportunity.point.y,choice:take?'take':'pass',
                reason:reason.join('_')||'model_choice'});
            print({decision:'opportunity',request:r.request_id,choice:action,lethal_now:lethal,worth_returning:worthReturning,
              action:defer?'retain':take?'collect':'pass',request_age_ms:r.request_age_ms,model_ms:r.result.elapsed_ms});
            if(loot&&take&&opportunity.point.generation!=null){
              const {who,generation,item_type}=opportunity.point;
              const point=tool('nearby_drops',{radius:60}).drops.find(d=>d.who===who&&d.generation===generation&&d.item_type===item_type);
              return {request:r.request_id,take:Boolean(point),point};
            }
            return defer?{request:r.request_id,deferred:threat}:{request:r.request_id,take};
            """);
        if (name is "reactive_travel" or "task_reactions" or "decision_travel" or "decision_reactions" or "joint_reactions") return Template(name,
            "task_reactions和decision_reactions注册整趟任务策略，目的地从event.execution的实际导航读取；travel版本另需destination并执行单段导航。input包含resources（item_type/count/tile_type/tile_name及可选frame_x/frame_y）、weapon_order、trash_types/drop_types、max_detour_tiles、health_reserve、contact_pass_types、allow_trigger_removal。decision版本默认启用weapon/movement/opportunity三维后台判断，decisions数组可单独启停作对照；instruction给当前意图，decision_interval_ms、decision_max_age_ms和decision_max_displacement_tiles调整更新及应用条件。判断期间原动作继续，只有执行具体干预才暂停并恢复。print记录每次采用的request_id、选择、耗时和动作结果。资源来源提前查证，策略源码可随现场修改。",
            "const policyOnly=" + (name is "task_reactions" or "decision_reactions" or "joint_reactions" ? "true" : "false") + ";\n"
            + (name == "task_reactions" ? "skill('safety_reactions',programs.safety_reactions.revision);\n" : "")
            + "const defaultDecisions=" + (name == "joint_reactions" ? "['combat','opportunity']" : name.StartsWith("decision_") ? "['weapon','movement','opportunity']" : "[]") + ";\n" + """
            const config=typeof input==='undefined'?null:input;
            if(!config||!policyOnly&&!config.destination||!Array.isArray(config.resources)||!Array.isArray(config.weapon_order)
                ||!Number.isFinite(config.max_detour_tiles)||!Number.isFinite(config.health_reserve))
              throw new Error('Fill destination, resources, weapon_order, max_detour_tiles and health_reserve');
            const handled=()=>({handled:true});
            const state=fields=>tool('get_state',{fields});
            const originalCombat=state(['agent']).agent;
            const dimensions=new Set(config.decisions??defaultDecisions);
            const decisionContext=String(Date.now());
            const queuedOpportunities=defaultDecisions.includes('opportunity')||dimensions.has('opportunity');
            const usedDecisions={},opportunities=new Map();
            let approvedOpportunity=false,activeOpportunity=null;
            const judge=(dimension,context,scene,instructions,criteria)=>{
              const r=tool('jev_judge',{channel:dimension,context,state:scene,
                interval_ms:config.decision_interval_ms??750,max_age_ms:config.decision_max_age_ms??2000,
                questions:{response:{type:'choice',instructions,criteria}}});
              if(r.status==='pending'||usedDecisions[dimension]===r.request_id) return null;
              if(r.status==='failed'){
                usedDecisions[dimension]=r.request_id;
                print({decision:dimension,request:r.request_id,error:r.result.error});
                return null;
              }
              return r;
            };
            const accept=(dimension,r,action)=>{
              usedDecisions[dimension]=r.request_id;
              print({decision:dimension,request:r.request_id,choice:r.result.answers.response.choice,
                request_age_ms:r.request_age_ms,model_ms:r.result.elapsed_ms,action});
            };
            const count=type=>state(['inventory_counts']).inventory_counts[type]??0;
            const protectedTypes=new Set([...config.resources.map(r=>r.item_type),...config.weapon_order,...(config.protected_types??[])]);
            const makeSpace=()=>{
              return skill('inventory_space',programs.inventory_space.revision,{protected_types:[...protectedTypes],
                trash_types:config.trash_types,drop_types:config.drop_types});
            };
            const worthwhile=(point,event,overrideBudget=false)=>{
              const destination=event.execution?.tool==='nav_to'?event.execution.args:config.destination;
              const a=tool('opportunity_assess',{x:point.x,y:point.y,...(destination?{destination}:{})});
              if(!a.ok||!overrideBudget&&(a.approach_direct_distance>config.max_detour_tiles
                  ||destination&&(a.route_relation?.extra_direct_distance??Infinity)>config.max_detour_tiles)) return false;
              return !blockedDetour(a,point)&&(approvedOpportunity||!a.hazards.some(h=>h.on_direct_corridor&&['lava','falling_block','trap_tile'].includes(h.kind)));
            };
            const blockedDetour=(assessment,point)=>assessment.hazards?.find(h=>h.kind==='trap_tile'
              &&Math.max(Math.abs(h.x-point.x),Math.abs(h.y-point.y))<=4);
            const collect=(resource,point,drop,event)=>{
              const actual=count(resource.item_type);
              if(actual>=resource.count) return handled();
              if(queuedOpportunities&&!approvedOpportunity){
                opportunities.set('resource:'+resource.item_type+':'+point.x+':'+point.y,{resource,point,drop});
                return handled();
              }
              if(actual>=resource.count||!worthwhile(point,event,drop&&approvedOpportunity)) return handled();
              if(!makeSpace()) return {handled:false,reason:'inventory_policy_needs_review'};
              const target={item_type:resource.item_type,count:Math.min(resource.count,actual+1)};
              if(!drop){
                target.tile_names=[resource.tile_name];
                if(resource.frame_x!=null) target.tile_frame_x=resource.frame_x;
                if(resource.frame_y!=null) target.tile_frame_y=resource.frame_y;
              }
              const r=tool('gather',{targets:[target],source_area:{x:point.x-2,y:point.y-2,width:6,height:6}});
              return {handled:r.outcome==='enough',result:r.outcome};
            };
            on('nearby_tile',event=>{
              const tile=event.evidence;
              const resource=config.resources.find(r=>r.tile_type===tile.tile_type
                &&(r.frame_x==null||r.frame_x===tile.frame_x)&&(r.frame_y==null||r.frame_y===tile.frame_y));
              return resource?collect(resource,tile,false,event):handled();
            });
            on('nearby_drop',event=>{
              const observed=event.evidence;
              const drop=tool('nearby_drops',{radius:60}).drops.find(d=>d.who===observed.who
                &&d.generation===observed.generation&&d.item_type===observed.item_type);
              if(!drop||drop.liquid_type===1&&drop.liquid_amount>0) return handled();
              const resource=config.resources.find(r=>r.item_type===drop.item_type);
              return resource?collect(resource,drop,true,event):handled();
            });
            on('nearby_chest',event=>{
              if(queuedOpportunities){
                opportunities.set('chest:'+event.evidence.x+':'+event.evidence.y,{point:event.evidence,chest:true});
                return handled();
              }
              if(!worthwhile(event.evidence,event)) return handled();
              if(!makeSpace()) return {handled:false,reason:'inventory_policy_needs_review'};
              const r=tool('collect_treasure',{x:event.evidence.x,y:event.evidence.y});
              print({opportunity:'chest',point:event.evidence,verified:r.new_chest_loot_verified===true,error:r.error,outcome:r.outcome});
              return {handled:true,outcome:r.new_chest_loot_verified===true?'looted':'deferred',reason:r.error??r.outcome};
            });
            on('inventory_full',()=>({handled:makeSpace()}));
            on('action_failed',event=>{
              if(event.result.outcome==='inventory_full') return {retry:makeSpace()};
              const failure=navigation_failure(event);
              return failure?skill('recover_navigation',programs.recover_navigation.revision,{...failure,allow_trigger_removal:config.allow_trigger_removal}):{retry:false};
            });
            let combatChoice='',decisionWeapon=originalCombat.combat_weapon_type,jointChosen=false;
            on('tick',event=>{
              const destination=event.execution?.tool==='nav_to'?event.execution.args:config.destination;
              const forecastContext=decisionContext+':'+destination?.x+':'+destination?.y;
              const combat=tool('combat_assess',{radius:25});
              if(dimensions.size&&combat.boss_present) return handled();
              const attacker=combat.recent_damage?.attacker;
              const recent=attacker&&combat.tick-combat.recent_damage.tick<=120;
              const threats=combat.targets.filter(n=>n.attackable&&(n.distance_tiles<=8
                ||recent&&n.who===attacker.npc_index&&n.type===attacker.npc_type));
              threats.sort((a,b)=>(recent&&a.who===attacker.npc_index?-1:0)-(recent&&b.who===attacker.npc_index?-1:0)
                ||a.distance_tiles-b.distance_tiles);
              let choice=null;
              for(const target of threats){
                const weapon=config.weapon_order.map(type=>target.weapons.find(w=>w.type===type
                  &&w.has_ammo&&w.mana_available&&w.line_or_reach_passed)).find(Boolean);
                if(weapon){choice={target,weapon};break;}
              }
              const terrain=tool('inspect_terrain',{radius:10});
              let scene;
              if(dimensions.size){
                const player=combat.player;
                const body=player.size_pixels;
                const spatialCombat={...combat,player:{hp:player.hp,max_hp:player.max_hp,
                  x:(player.pos.x+body.width/2)/16,y:(player.pos.y+body.height/2)/16,
                  width:body.width/16,height:body.height/16,
                  vx:player.velocity.x*60/16,vy:player.velocity.y*60/16,
                  controls:player.controls,extra_jump_available:player.extra_jump_available,wing_time:player.wing_time},
                  targets:combat.targets.map(({vx_pixels_per_tick,vy_pixels_per_tick,...n})=>
                    ({...n,vx:vx_pixels_per_tick*60/16,vy:vy_pixels_per_tick*60/16})),
                  projectiles:(combat.projectiles??[]).map(({vx_pixels_per_tick,vy_pixels_per_tick,...p})=>
                    ({...p,vx:vx_pixels_per_tick*60/16,vy:vy_pixels_per_tick*60/16}))};
                scene={instruction:config.instruction??'',destination,combat:spatialCombat,terrain,
                  coordinates:'World tiles; x right, y down. Entity x/y are centers; vx/vy are tiles per second. Terrain coordinates are tile cells.'};
              }
              const encounter=combat.targets.filter(n=>n.contact_damage>0).map(n=>n.who+':'+n.type).join(',');
              if(dimensions.has('weapon')&&encounter){
                const weapons=new Map();
                for(const target of combat.targets) for(const weapon of target.weapons)
                  if(target.attackable&&weapon.has_ammo&&weapon.mana_available&&weapon.line_or_reach_passed) weapons.set(weapon.type,weapon.name);
                if(weapons.size===1){
                  const type=weapons.keys().next().value;
                  if(type!==decisionWeapon&&!tool('set_combat',{weapon_type:type}).error) decisionWeapon=type;
                }else if(weapons.size>1){
                  const criteria=Object.fromEntries([...weapons].map(([type,name])=>['weapon_'+type,name]));
                  const r=judge('weapon',decisionContext,scene,
                    'Which weapon best supports travel? Compare reachable targets and their post-defense DPS in combat.targets.',criteria);
                  if(r){
                    const type=Number(r.result.answers.response.choice.slice(7));
                    if(!weapons.has(type)) accept('weapon',r,'discarded_weapon_unavailable');
                    else if(type!==decisionWeapon){
                      const applied=tool('set_combat',{weapon_type:type});
                      if(!applied.error) decisionWeapon=type;
                      accept('weapon',r,applied.error??'weapon_type:'+type);
                    } else accept('weapon',r,'unchanged');
                  }
                }
              }
              const fallback=config.weapon_order.find(type=>combat.targets.some(n=>n.weapons.some(w=>w.type===type&&w.has_ammo&&w.mana_available)))
                ??originalCombat.combat_weapon_type;
              const key=choice?choice.weapon.type+':'+choice.target.who:'preferred:'+fallback;
              if((!dimensions.has('weapon')&&(!dimensions.has('combat')||!jointChosen)||!encounter)&&key!==combatChoice){
                const r=tool('set_combat',choice?{auto_attack:true,weapon_type:choice.weapon.type}
                  :{auto_attack:originalCombat.auto_attack,weapon_type:fallback});
                if(r.error) return {handled:false,reason:r.error};
                combatChoice=key;
              }
            """ + (name == "joint_reactions" ? """
              if(dimensions.has('combat')&&destination){
                const r=skill('joint_combat',config.combat_skill_revision,{context:forecastContext,destination,
                  instruction:config.instruction,last_request:usedDecisions.combat,
                  interval_ms:config.decision_interval_ms,max_age_ms:config.decision_max_age_ms},'combat');
                if(r.request_id) usedDecisions.combat=r.request_id;
                if(r.applied){decisionWeapon=r.weapon_type;jointChosen=true;}
              }
            """ : "") + """
              if(dimensions.has('movement')&&destination&&(encounter||combat.projectiles?.length)){
                const player=scene.combat.player;
                const movementScene={...scene,combat:{...scene.combat,
                  targets:scene.combat.targets.map(({weapons,...n})=>({...n,dx:n.x-player.x,dy:n.y-player.y})),
                  projectiles:scene.combat.projectiles.map(p=>({...p,dx:p.x-player.x,dy:p.y-player.y}))}};
                const r=judge('movement',decisionContext+':'+destination.x+':'+destination.y,movementScene,
                  'Which movement best avoids enemy contact and projectile damage over the next half second, considering the local terrain? Attacks can continue during every movement. The journey resumes after the response.',
                  {follow_route:'Keep the currently observed movement keys in combat.player.controls while navigation continues.',
                    left:'Move left for 12 frames, then resume the journey.',right:'Move right for 12 frames, then resume the journey.',
                    jump_left:'Move left and hold jump for 12 frames, then resume the journey.',
                    jump_right:'Move right and hold jump for 12 frames, then resume the journey.'});
                if(r){
                  const answer=r.result.answers.response.choice;
                  const dx=scene.combat.player.x-r.input_state.combat.player.x;
                  const dy=scene.combat.player.y-r.input_state.combat.player.y;
                  if(dx*dx+dy*dy>(config.decision_max_displacement_tiles??6)**2)
                    accept('movement',r,'discarded_displacement');
                  else {
                    accept('movement',r,answer);
                    if(answer!=='follow_route'){
                      const keys=[answer.endsWith('left')?'left':'right'];
                      if(answer.startsWith('jump_')) keys.push('jump');
                      const began=Date.now();
                      const moved=tool('act',{steps:[{keys,until:{frames:12}}]});
                      print({decision_motion_result:answer,elapsed_ms:Date.now()-began,result:moved.outcome??moved.error});
                      return handled();
                    }
                  }
                }
              }
              if(queuedOpportunities&&opportunities.size){
                const px=combat.player.pos.x/16,py=combat.player.pos.y/16;
                const [id,opportunity]=activeOpportunity&&opportunities.has(activeOpportunity)
                  ?[activeOpportunity,opportunities.get(activeOpportunity)]:[...opportunities].sort((a,b)=>
                  Math.hypot(a[1].point.x-px,a[1].point.y-py)-Math.hypot(b[1].point.x-px,b[1].point.y-py))[0];
                const assessment=tool('opportunity_assess',{x:opportunity.point.x,y:opportunity.point.y,
                  ...(destination?{destination}:{})});
                if(opportunity.resource&&count(opportunity.resource.item_type)>=opportunity.resource.count
                  ||!assessment.ok||opportunity.resource&&!opportunity.drop&&(!assessment.target.has_tile
                  ||assessment.target.tile_type!==opportunity.resource.tile_type))
                  opportunities.delete(id);
                else if(blockedDetour(assessment,opportunity.point)){
                  print({opportunity:id,outcome:'deferred',reason:'trap_at_target',hazard:blockedDetour(assessment,opportunity.point)});
                  opportunities.delete(id);activeOpportunity=null;
                }
                else if(opportunity.drop||assessment.approach_direct_distance<=25){
                  activeOpportunity=id;
                  if(opportunity.drop&&event.execution?.tool==='nav_to') opportunity.resume=destination;
                  let take=opportunity.take;
                  if(dimensions.has('opportunity')){
                    if(take==null){
                      const r=skill('opportunity_decision',0,{scene,opportunity,assessment,config,context:decisionContext+':'+id,
                        last:usedDecisions.opportunity,loot:opportunity.drop,primary:event.execution?.tool});
                      if(r.request) usedDecisions.opportunity=r.request;
                      if(r.deferred) opportunity.deferred=r.deferred;
                      if(r.point) opportunity.point=r.point;
                      take=opportunity.take=r.take;
                    }
                  } else if(assessment.approach_direct_distance<=config.max_detour_tiles) take=worthwhile(opportunity.point,event);
                  if(take&&!opportunity.drop&&assessment.approach_direct_distance>config.max_detour_tiles) take=null;
                  if(take!=null){opportunities.delete(id);activeOpportunity=null;}
                  if(take){
                    approvedOpportunity=true;
                    try {
                      if(opportunity.chest){
                        if(makeSpace()) tool('collect_treasure',{x:opportunity.point.x,y:opportunity.point.y});
                      } else {
                        const gathered=collect(opportunity.resource,opportunity.point,opportunity.drop,event);
                        if(gathered.result==='enough'&&event.execution?.tool==='idle'&&opportunity.resume)
                          tool('nav_to',opportunity.resume);
                      }
                    } finally {approvedOpportunity=false;}
                    return handled();
                  }
                } else activeOpportunity=null;
              }
              const thorn=destination&&terrain.near_body_tiles.find(t=>(config.contact_pass_types??[]).includes(t.type)
                &&t.touch_damage>0&&(t.in_body||t.x===terrain.player_bounds.right+1&&destination.x>t.x
                  ||t.x===terrain.player_bounds.left-1&&destination.x<t.x));
              if(thorn&&combat.player.hp-thorn.touch_damage>=config.health_reserve){
                const direction=destination.x>=combat.player.pos.x/16?'right':'left';
                const r=tool('act',{steps:[{keys:[direction],until:{frames:6}}]});
                if(r.error) return {handled:false,reason:r.error};
              }
              return handled();
            """ + (name == "task_reactions" ? "},{append:true});\n" : "});\n") + """
            const tileTypes=[...new Set(config.resources.map(r=>r.tile_type).filter(Number.isInteger))];
            tool('watch',{events:[...(tileTypes.length?['nearby_tile']:[]),'nearby_drop','nearby_chest','inventory_full'],
              tile_types:tileTypes,
              radius:25,loot_chests_in_reach:!queuedOpportunities});
            if(policyOnly) return {registered:true};
            try { return step('travel',()=>tool('nav_to',config.destination)); }
            finally { tool('set_combat',{auto_attack:originalCombat.auto_attack,weapon_type:originalCombat.combat_weapon_type}); }
            """);
        if (name == "hunt_drops") return Template(name,
            "刷怪掉落材料时用这个技能。传target:{item_type,count,npc_types}及可选site:{x,y}、biome_flag、depth_flag、source_area。进区后优先捡目标掉落，再接近实际刷出的敌人并攻击。没有敌人或掉落时返回新证据。Hunt observed enemies and collect the specified drop.",
            """
            const {target,site,biome_flag,depth_flag,source_area}=input??{};
            if(!target||!Array.isArray(target.npc_types)||target.npc_types.length===0)
              return {error:'verified_npc_sources_required'};
            const fields=['player','depth','inventory_counts'];
            let state=tool('get_state',{fields});
            const enough=s=>(s.inventory_counts[target.item_type]??0)>=target.count;
            const inArea=s=>(!biome_flag||s.player.biome_flags[biome_flag]===true)&&(!depth_flag||s.depth[depth_flag]===true);
            if(enough(state))return {status:'collected',count:state.inventory_counts[target.item_type]};
            if(site&&(!inArea(state)||!biome_flag&&!depth_flag)){
              const approach=tool('nav_to',{x:site.x,y:site.y,mode:'travel'});
              if(!approach.done)return {status:'needs_review',reason:'hunting_site_unreached',approach};
              state=tool('get_state',{fields});
            }
            if(!inArea(state))return {status:'needs_review',reason:'wrong_hunting_biome_or_depth',
              biome:state.player.biome_flags,depth:state.depth};
            const result=tool('gather',{targets:[target],source_area,approach_observed_enemies:true});
            const count=tool('get_state',{fields:['inventory_counts']}).inventory_counts[target.item_type]??0;
            return {status:count>=target.count?'collected':result.outcome==='source_unavailable'?'no_target':'needs_review',count,needed:target.count,
              outcome:result.outcome,
              reason:result.outcome==='source_unavailable'?'no_observed_enemy_or_drop':result.error??result.outcome,
              last_outcome:result.last_result?.result?.outcome,actions:result.actions};
            """);
        if (name == "gather_route") return Template(name,
            "内置参数化采集技能，可直接调用revision=0。input含gather_args及最多8项已观察的waypoints。每项可以只给source_area，由gather接近目标，或给x/y及可选mode/source_area，先导航再采集。可传inventory_policy作为inventory_space的输入，背包满时腾位并重试当前来源。当前来源耗尽或无法到达时切换到下一项，按实际库存验收。",
            """
            const config=typeof input==='undefined'?null:input;
            if(!config?.gather_args?.targets||!Array.isArray(config.waypoints)||config.waypoints.length>8)
              throw new Error('input needs gather_args.targets and up to eight observed waypoints');
            const targets=config.gather_args.targets;
            const counts=()=>{
              const inventory=tool('get_state',{fields:['inventory_counts']}).inventory_counts;
              return targets.map(t=>({type:t.item_type,wanted:t.count,
                actual:inventory[t.item_type]??0}));
            };
            let args=config.gather_args;
            const visited=[];
            let index=0;
            while(true){
              const current=counts();
              if(current.every(t=>t.actual>=t.wanted)) return {status:'collected',counts:current,visited};
              let result=tool('gather',args);
              if(result.outcome==='inventory_full'&&config.inventory_policy
                &&skill('inventory_space',0,{...config.inventory_policy,
                  protected_types:[...(config.inventory_policy.protected_types??[]),...targets.map(t=>t.item_type)]}))
                result=tool('gather',args);
              if(result.outcome==='enough'){
                const actual=counts();
                if(actual.every(t=>t.actual>=t.wanted)) return {status:'collected',counts:actual,visited};
                return {status:'needs_review',reason:'inventory_changed',counts:actual,result};
              }
              if(!['source_unavailable','source_area_exhausted','navigation_no_progress'].includes(result.outcome))
                return {status:'needs_review',reason:'collection_blocked',result,visited};
              while(true){
                const point=config.waypoints[index++];
                if(!point) return {status:'needs_review',reason:'prepared_sources_exhausted',result,visited};
                if(Number.isInteger(point.x)&&Number.isInteger(point.y)){
                  const travel=tool('nav_to',{x:point.x,y:point.y,mode:point.mode??'travel'});
                  if(travel.error==='navigation_goal_isolated'||travel.error==='navigation_incomplete'
                    &&['no_progress','no_route'].includes(travel.outcome)){
                    visited.push({x:point.x,y:point.y,error:travel.error,outcome:travel.outcome,reason:travel.reason});
                    continue;
                  }
                  if(travel.done!==true) return {status:'needs_review',reason:'approach_blocked',travel,visited};
                  visited.push({x:point.x,y:point.y});
                }else if(point.source_area){
                  visited.push({source_area:point.source_area});
                }else throw new Error('waypoint needs coordinates or an observed source_area');
                args={...config.gather_args,source_area:point.source_area};
                break;
              }
            }
            """);
        if (name == "recover_pressure_plate") return Template(name,
            "写入DAG节点on_failure的局部恢复示例。先按任务权限填写allow_trigger_removal、实际pick_slot/pick_type；宿主提供failure。依据原动作失败证据和当前机关变体拆除压力板，核验后恢复原句柄；未覆盖或修复失败交回审阅。原脚本与采集进度保留。",
            """
            const config = null;
            if(!config||config.allow_trigger_removal!==true||typeof failure==='undefined')
              return {status:'needs_review',reason:'trigger_removal_policy_required'};
            const result=failure.result?.value?.blocked??failure.result?.value?.collection??failure.result;
            const nav=result?.last_result?.result?.navigation??result?.navigation??result;
            if(nav?.error!=='navigation_near_trap'||!nav.trap_tiles?.length||nav.trap_tiles.some(t=>t.kind!=='pressure_plate'))
              return {status:'needs_review',reason:'uncovered_failure',handle:failure.handle};
            const inventory=tool('get_state',{fields:['inventory_slots']}).inventory_slots;
            if(!inventory.some(i=>i.slot===config.pick_slot&&i.type===config.pick_type&&i.stack>0))
              return {status:'needs_review',reason:'configured_pick_changed'};
            const same=(a,b)=>a.x===b.x&&a.y===b.y&&a.type===b.type&&a.frame_x===b.frame_x&&a.frame_y===b.frame_y;
            let removed=0;
            for(const trap of nav.trap_tiles){
              const current=tool('inspect_terrain',{}).trap_tiles;
              if(!current.some(t=>same(t,trap))) return {status:'needs_review',reason:'trap_evidence_changed',trap};
              const r=tool('use_item',{slot:config.pick_slot,x:trap.x,y:trap.y});
              if(r.outcome!=='removed') return {status:'needs_review',reason:'trigger_not_removed',result:r};
              if(tool('inspect_terrain',{}).trap_tiles.some(t=>same(t,trap)))
                return {status:'needs_review',reason:'trigger_still_present',trap};
              removed++;
            }
            const resumed=tool('action_control',{handle:failure.handle,command:'resume'});
            return {removed,handle:resumed.handle,status:resumed.status,error:resumed.error};
            """);
        if (name == "observe_boss_control") return Template(name,
            "Boss控制器已交接后，在所属DAG节点中观察。config.boss_type可限定Boss，required_axes可设horizontal/vertical。每秒读取即时预览，所需移动轴缺失、危险事件或Boss离场就交回模型，保留控制器运行；离场后由宿主条件验收击败事实。可按现场修改观察条件。",
            """
            const config = null;
            if(!config) throw new Error('Fill config.boss_type and required_axes from the combat plan');
            const required=config.required_axes??[];
            if(required.some(axis=>!['horizontal','vertical'].includes(axis))) throw new Error('required_axes needs horizontal/vertical');
            for(let sample=0;sample<40;sample++) {
              const state=tool('boss_status');
              const bosses=(state.active_bosses??[]).filter(b=>config.boss_type==null||b.type===config.boss_type);
              if(!bosses.length) return {status:'verify',reason:'boss_absent',next:'Verify actual defeat condition in owning DAG node'};
              const snapshot=state.movement_snapshot;
              if(state.input_gate||!state.movement_enabled||!state.movement_permitted)
                return {status:'yield',reason:'controller_unavailable',controller:state};
              if(snapshot?.source==='live_preview') {
                const options=snapshot.options??[];
                const missing=required.filter(axis=>!options.some(option=>(axis==='horizontal'?/Left|Right/:/Up|Down/).test(option.direction)));
                if(missing.length) return {status:'yield',reason:'movement_axis_unavailable',missing,bosses,movement:snapshot};
              }
              const observed=tool('script_events',{wait_ms:1000,max_events:8});
              const danger=(observed.events??[]).filter(event=>['low_health','suffocating','player_died','boss_appeared'].includes(event.kind));
              if(danger.length) return {status:'yield',reason:'combat_observation',events:danger,bosses};
            }
            return {status:'yield',reason:'combat_review_interval',next:'Inspect damage, equipment and continued controller state'};
            """);
        if (name == "navigate_observe") return Template(name,
            "配置destination世界格坐标，写入所属DAG节点script，以run_script({task_node:id,background:true})启动。宿主立即返回后台句柄；脚本直接执行导航，Agent同时观察和准备后继。step保留实际完成效果。",
            """
            const config = null;
            if(!config) throw new Error('Fill config.destination with a verified destination');
            const result=step('navigation',()=>{
              const r=tool('nav_to',config.destination);
              if(r.error||r.done!==true) throw new Error(JSON.stringify(r));
              return {done:r.done,state:r.state};
            });
            return {status:'arrived',evidence:result,next:'Verify owning DAG node'};
            """);
        if (name == "collect_detour") return Template(name,
            "仅在已判断值得绕路后调用。配置route_handle和gather_args；须在拥有原导航的DAG节点中执行。保存原句柄、暂停、采集；多次运行同一workflow检查进度，采集完成后恢复原导航。不会自行认定所有宝物必拿。",
            """
            const config = null;
            if(!config) throw new Error('Fill config.route_handle and verified gather_args');
            const original=step('pause_route',()=>{
              const a=tool('action_query',{handle:config.route_handle});
              if(a.tool!=='nav_to'||!['running','paused'].includes(a.status)) throw new Error(JSON.stringify(a));
              if(a.status==='running'){
                const p=tool('action_control',{handle:a.handle,command:'pause'});
                if(p.error||p.status!=='paused') throw new Error(JSON.stringify(p));
              }
              return {handle:a.handle};
            });
            const collection=step('collect',()=>{
              const a=tool('action_start',{tool:'gather',args:config.gather_args});
              if(a.error||!a.handle) throw new Error(JSON.stringify(a));
              return {handle:a.handle};
            });
            const result=tool('action_query',{handle:collection.handle});
            if(result.status==='running') return {status:'running',handle:collection.handle,route_handle:original.handle};
            if(result.status!=='completed'||result.result?.outcome!=='enough')
              return {status:'needs_review',collection:result,route_handle:original.handle};
            const resumed=step('resume_route',()=>{
              const r=tool('action_control',{handle:original.handle,command:'resume'});
              if(r.error||r.status!=='running') throw new Error(JSON.stringify(r));
              return {handle:r.handle,status:r.status};
            });
            return {status:'collected_route_resumed',collection:result.result,route:resumed};
            """);
        if (name == "use_life_crystals") return Template(name,
            "采集并吃生命水晶时用skill(name,0,{target_health,route_biome:'auto'},key)，按估计行走和挖掘代价选择附近天然洞穴。明确要求群系时可填forest、snow或jungle。route_biome不能和固定source_area并用。采集默认使用原版普通生命水晶方块Heart。只吃背包水晶时仅填target_health。 To find and consume crystals, pass route_biome:'auto' or a required biome. Pass only target_health to consume crystals already carried.",
            """
            const config = typeof input==='undefined'?null:input;
            if(!config||!Number.isInteger(config.target_health)||config.target_health<100||config.target_health>400)
              throw new Error('Pass input.target_health between 100 and 400');
            const observe=()=>tool('get_state',{fields:['player','inventory_slots','permanent_max_health','depth']});
            const routeBiome=config.route_biome;
            let biome=routeBiome==='auto'?null:routeBiome;
            if(routeBiome&&!['auto','forest','snow','jungle'].includes(routeBiome))
              throw new Error('Pass route_biome: auto, forest, snow or jungle');
            if(routeBiome&&config.gather_args?.source_area)
              throw new Error('route_biome cannot use a fixed source_area');
            const gatherArgs=routeBiome||config.gather_args?{...config.gather_args,
              targets:(config.gather_args?.targets??[{item_type:29,count:1}]).map(target=>{
                if(target.item_type!==29)return target;
                return {...target,tile_names:(target.tile_names??['Heart']).map(name=>
                  name.toLowerCase().replaceAll(' ','')==='lifecrystal'?'Heart':name)};
              })}:null;
            let cave=null,line=[],cursor=0,loaded=false,nextOffset=null,prefetched=false;
            const localAttempts=new Set();
            const visitedStands=[];
            const rememberStand=travel=>{
              const feet=travel.arrival?.feet;
              if(!travel.done||travel.state?.on_ground!==true||!feet)return travel;
              if(!visitedStands.some(p=>p.x===feet.x&&p.y===feet.y)){
                visitedStands.push({x:feet.x,y:feet.y});
                if(visitedStands.length>12)visitedStands.shift();
              }
              return travel;
            };
            let localSurvey=null;
            const localAdvance=(searchFarther=false)=>{
              const nearby=tool('early_descent',{local_only:true,survey_alternatives:searchFarther});
              if(searchFarther)localSurvey={origin:nearby.origin,reason:nearby.reason,alternatives:nearby.alternatives};
              const targets=[nearby.target,...(nearby.alternatives?.dry??[])];
              const target=targets.find(p=>p&&!p.falling_terrain?.dense_falling_terrain&&!localAttempts.has(p.x+','+p.y));
              if(!target)return null;
              const {x,y}=target;
              localAttempts.add(x+','+y);
              return rememberStand(tool('nav_to',{x,y,mode:'stand',open_only:true,avoid_pressure_plates:true}));
            };
            const advance=player=>{
              const x=player.pos.x/16,y=(player.pos.y+(player.size_pixels?.height??42))/16-1;
              const navigate=(gx,gy)=>rememberStand(tool('nav_to',{x:gx,y:gy,mode:'travel',avoid_pressure_plates:true}));
              if(cave===null){
                if(biome&&!prefetched){tool('descent_route',{name:biome,dry:true,prefetch:true});prefetched=true;}
                const local=localAdvance();
                if(local?.done===true)return local;
                const survey=tool('early_descent',biome?{biome}:{});
                const selected=biome?survey.route:(survey.candidates??[])
                  .filter(r=>r.reason==null&&r.waypoints?.length)
                  .sort((a,b)=>a.score-b.score)[0];
                if(!biome&&!selected)return {error:'natural_route_unavailable',
                  candidates:survey.candidates?.map(({biome,reason,obstruction})=>({biome,reason,obstruction}))};
                if(!biome){
                  biome=selected.biome;
                  tool('descent_route',{name:biome,dry:true,prefetch:true});
                  prefetched=true;
                }
                cave=selected?.waypoints??[];
              }
              while(cave.length){
                const point=cave.shift();
                if(point.y<Math.floor(y)||Math.abs(point.x-x)+Math.abs(point.y-y)<2)continue;
                return navigate(point.x,point.y);
              }
              let previous=loaded?cursor:null;
              if(!loaded){
                const route=tool('descent_route',{name:biome,dry:true,limit:512});
                if(!route.found||!route.line?.length)return {error:'natural_route_unavailable',biome};
                loaded=true;
                line=route.line;
                nextOffset=route.next_offset;
                if(route.resume?.from?.below_surface){
                  const join=route.resume.local_join;
                  if(!join)return {error:'no_open_descent_join',biome,resume:route.resume};
                  const start=join.offset-(route.line_offset??0);
                  if(!line[start])return {error:'natural_route_page_unavailable',biome,resume:route.resume};
                  cursor=start;
                  if(Math.abs(join.x-x)+Math.abs(join.y-y)>=2)return navigate(join.x,join.y);
                }
              }
              let best=Infinity;
              for(let i=cursor;i<line.length;i++){
                const delta=Math.abs(line[i][0]-x)+Math.abs(line[i][1]-y);
                if(delta<=best){best=delta;cursor=i;}
              }
              if(cursor>=line.length-1){
                if(nextOffset==null)return {error:'natural_route_exhausted',biome};
                const page=tool('descent_route',{name:biome,dry:true,limit:512,offset:nextOffset});
                if(!page.line?.length||page.line_offset!==nextOffset)return {error:'natural_route_page_unavailable',biome};
                nextOffset=page.next_offset;
                line=page.line;
                cursor=0;
                previous=null;
              }
              cursor=Math.min(Math.max((previous??cursor)+28,cursor),line.length-1);
              const [goalX,goalY]=line[cursor];
              return navigate(goalX,goalY);
            };
            let state=observe();
            while(state.permanent_max_health<config.target_health){
              let crystal=state.inventory_slots.find(i=>i.type===29&&i.stack>0);
              if(!crystal){
                if(!gatherArgs) return {status:'missing_crystals',permanent_health:state.permanent_max_health,
                  target:config.target_health,next:'Pass route_biome:auto to find and collect crystals as well as consume them.'};
                const below=state.depth?.underground||state.depth?.cavern||state.depth?.underworld;
                const natural=gatherArgs.natural_crystal_routes??!below;
                const collection=tool('gather',{...gatherArgs,...(routeBiome?{natural_crystal_routes:natural}:{}),
                  crystal_route_count:Math.ceil((config.target_health-state.permanent_max_health)/20)});
                state=observe();
                if(state.permanent_max_health>=config.target_health) break;
                crystal=state.inventory_slots.find(i=>i.type===29&&i.stack>0);
                if(!crystal&&routeBiome&&gatherArgs.natural_crystal_routes!==false&&['source_unavailable','navigation_no_progress','early_underground_desert_destination'].includes(collection.outcome)){
                  const travel=advance(state.player);
                  if(travel.done===true){state=observe();continue;}
                  const local=localAdvance(true);
                  if(local?.done===true){state=observe();continue;}
                  const origin=localSurvey?.origin;
                  const recent_stands=visitedStands.filter(p=>p.x!==origin?.x||p.y!==origin?.y).slice(-5).reverse();
                  return {status:'needs_review',travel,local_survey:localSurvey,recent_stands,collection,permanent_health:state.permanent_max_health};
                }
                if(!crystal&&collection.outcome!=='enough') return {status:'needs_review',collection,permanent_health:state.permanent_max_health};
                if(!crystal) return {status:'needs_review',reason:'collection_inventory_changed',collection};
              }
              const before=state.permanent_max_health;
              const use=tool('use_item',{slot:crystal.slot,x:Math.floor(state.player.pos.x/16),y:Math.floor(state.player.pos.y/16),duration_ticks:30});
              state=observe();
              if(state.permanent_max_health<=before) return {status:'needs_review',reason:'permanent_health_did_not_increase',before,actual:state.permanent_max_health,use};
            }
            return {status:'target_met',permanent_health:state.permanent_max_health,next:'Verify permanent_health DAG condition'};
            """);
        if (name != "sample_tile_variants") return new JsonObject { ["available"] = new JsonArray(Templates.Select(n => (JsonNode)JsonValue.Create(n)).ToArray()) };
        return new JsonObject { ["name"] = name,
            ["detail"] = "可编辑示例，不会自动执行。填入已暂停或失败的gather句柄、目标物品及总数、查证的方块名、source_area和max_samples；保存后用稳定workflow和event_delivery:script执行。仅试采本区域，未达目标须继续规划；不推断Wiki样式与frame关系。",
            ["code"] = """
                const config = null;
                if(!config) throw new Error('Read current action and fill config before execution');
                const {handle,item_type,count,tile_name,source_area,max_samples}=config;
                if(!Number.isInteger(max_samples)||max_samples<1||max_samples>12) throw new Error('max_samples must be 1..12');
                const inventory=()=>tool('get_state',{fields:['inventory_counts']}).inventory_counts[item_type]??0;
                const readEvents=()=>{
                  const notice=tool('script_events',{wait_ms:0,max_events:16});
                  if(notice.remaining_events) tool('decision_point',{reason:'Review remaining opportunities before sampling',evidence:{handle,notice}});
                  return notice.events.filter(e=>!(['action_finished','target_acquired'].includes(e.kind)&&e.evidence?.handle===handle));
                };
                const original=tool('action_query',{handle});
                if(original.tool!=='gather') throw new Error('Expected original gather handle');
                if(original.status==='running'){
                  const paused=tool('action_control',{handle,command:'pause'});
                  if(paused.error) throw new Error(JSON.stringify(paused));
                }
                const found=tool('find_tiles',{name:tile_name,n:1,source_area});
                const decisions=[];
                for(const variant of found.variants.slice(0,max_samples)){
                  if(inventory()>=count) break;
                  const c=variant.nearest;
                  const result=step('sample:'+handle+':'+c.x+':'+c.y+':'+c.frame_x+':'+c.frame_y,()=>{
                    const events=readEvents();
                    if(events.length) tool('decision_point',{reason:'Review observed events before sampling',evidence:{handle,events}});
                    const assessment=tool('opportunity_assess',{x:c.x,y:c.y});
                    if(!assessment.ok) tool('decision_point',{reason:'Source access unknown; choose approach or skip',evidence:{handle,candidate:c,assessment}});
                    const hazards=assessment.hazards.filter(h=>h.on_direct_corridor||Math.abs(h.x-c.x)<=1&&Math.abs(h.y-c.y)<=2);
                    if(hazards.length) return {decision:'skip',x:c.x,y:c.y,reason:'observed hazard near approach or target',hazards};
                    const before=inventory();
                    const resumed=tool('action_control',{handle,command:'resume',args:{targets:[{item_type,count,tile_names:[tile_name],
                      tile_frame_x:c.frame_x,tile_frame_y:c.frame_y}],source_area:{x:c.x-1,y:c.y-1,width:3,height:3}}});
                    if(resumed.error) throw new Error(JSON.stringify(resumed));
                    let action;
                    do{
                      action=tool('action_query',{handle,wait_ms:1000});
                      const events=readEvents();
                      if(events.length||action.status==='paused') tool('decision_point',{reason:'Review sample interruption',evidence:{handle,events,status:action.status}});
                    }while(action.status==='running');
                    const after=inventory();
                    if(action.status!=='completed'&&!['source_unavailable','source_needs_review'].includes(action.result?.outcome))
                      tool('decision_point',{reason:'Sample failed; inspect before another action',evidence:{handle,result:action.result,before,after}});
                    return {decision:'sample',x:c.x,y:c.y,frame_x:c.frame_x,frame_y:c.frame_y,before,after,gained:after-before,outcome:action.result?.outcome};
                  });
                  decisions.push(result);
                }
                const actual=inventory();
                return {handle,actual,wanted:count,target_met:actual>=count,decisions,next:actual>=count?'verify task condition':'review samples and choose remaining sources'};
                """ };
    }

    static bool ValidProgramName(string name) => !string.IsNullOrEmpty(name) && name.Length <= 80
        && name.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-');

    string FilePath(string name)
    {
        if (!ValidProgramName(name))
            throw new ArgumentException("技能名限1到80个汉字、字母、数字、下划线或短横线。Skill names allow 1–80 letters, digits, underscores or hyphens.");
        return Path.Combine(directory, name + ".json");
    }

    internal sealed record WeaponMove(string Program, int Revision, string Weapon, bool Secondary, int Hold,
        int Cooldown, float AimX, float AimY, float Dx, float Dy, int Damage, string Effect, string Observation,
        string Source = "weapon", string Key = null, int[] Hits = null, bool Travel = false,
        int[] UnattributedTargetStrikes = null, JsonObject Ballistics = null)
    {
        internal string DamageEvidence()
        {
            var evidence = new JsonObject
            {
                ["attributed_only"] = Damage,
                ["hit_tick_damage_pairs"] = JsonSerializer.SerializeToNode(Hits ?? Array.Empty<int>()),
                ["reported_effect"] = Effect
            };
            if (Ballistics?["observed_immunity"] is JsonArray { Count: > 0 } windows)
            {
                evidence["observed_immunity"] = windows.DeepClone();
                evidence["immunity_note"] = "Sampled from press without HP loss. Cause and repeatability unverified.";
            }
            if (UnattributedTargetStrikes is { Length: > 0 } other)
            {
                evidence["unattributed_tick_npc_damage"] = JsonSerializer.SerializeToNode(other);
                evidence["possible_extra_if_related"] = other.Where((_, i) => i % 3 == 2).Sum(v => (long)v);
            }
            return "Trial evidence: " + evidence.ToJsonString() +
                ". Estimate the full effect including reported delayed hits. Attributed damage alone is not a cap. Unattributed strikes may be unrelated or overlap the report.";
        }
    }

    internal static volatile int CombatVersion;

    string ProfilePath => Path.Combine(directory, "..", "weapon_profiles.json");

    internal JsonObject WeaponNotes()
    {
        lock (gate)
            return File.Exists(ProfilePath) ? JsonNode.Parse(File.ReadAllText(ProfilePath)).AsObject() : new();
    }

    internal JsonObject WeaponProfile(string weapon, JsonObject args)
    {
        if (string.IsNullOrWhiteSpace(weapon) || weapon.Length > 160 || !weapon.Contains('/') || weapon == "Terraria/0")
            return new JsonObject { ["error"] = "identify_weapon_by_internal_key" };
        JsonObject profile;
        lock (gate)
        {
            var all = WeaponNotes();
            profile = (all[weapon] ??= new JsonObject { ["weapon"] = weapon, ["revision"] = 0, ["claims"] = new JsonObject() }).AsObject();
            if (args["trait"] != null || args["usage"] != null)
            {
                string mode = args["mode"]?.ToString(), source = args["provenance"]?.ToString();
                string trait = args["trait"]?.ToString().Trim(), value = args["usage"]?.ToString().Trim();
                if (mode is not ("primary" or "secondary" or "both") || source is not ("player" or "wiki" or "inference")
                    || string.IsNullOrEmpty(trait) || trait.Length > 96 || value == null || value.Length > 160)
                    return new JsonObject { ["error"] = "provide mode, provenance, trait and usage" };
                int revision = profile["revision"].GetValue<int>();
                if (args["expected_revision"]?.GetValue<int>() != revision)
                    return new JsonObject { ["error"] = "reread_weapon_profile", ["revision"] = revision };
                var claims = profile["claims"].AsObject();
                string key = mode + "/" + source + "/" + trait;
                if (value.Length == 0) claims.Remove(key);
                else claims[key] = value;
                profile["revision"] = revision + 1;
                Directory.CreateDirectory(directory);
                WriteProgram(ProfilePath, all);
            }
            profile = profile.DeepClone().AsObject();
        }
        profile["trials"] = new JsonArray(CombatMoves(weapon).Where(m => m.Source == "weapon")
            .Select(m => (JsonNode)new JsonObject { ["mode"] = m.Secondary ? "secondary" : "primary",
                ["id"] = m.Observation, ["hold_ticks"] = m.Hold, ["reported_cooldown_ticks"] = m.Cooldown,
                ["effect"] = m.Effect, ["observed"] = m.Ballistics?.DeepClone(), ["hits_tick_damage"] = JsonSerializer.SerializeToNode(m.Hits),
                ["unattributed_tick_npc_damage"] = JsonSerializer.SerializeToNode(m.UnattributedTargetStrikes) }).ToArray());
        return profile;
    }

    internal static JsonArray ImmunityWindows(JsonArray frames, bool immuneBefore, int hpBefore)
    {
        var windows = new JsonArray();
        JsonObject current = null;
        foreach (var frame in frames)
        {
            int hp = frame["hp"].GetValue<int>();
            if (frame["immune"].GetValue<bool>())
            {
                if (current == null)
                {
                    current = new JsonObject { ["start"] = frame["frame"].DeepClone(), ["ticks"] = 0 };
                    if (immuneBefore) current["preexisting"] = true;
                    windows.Add(current);
                }
                current["ticks"] = current["ticks"].GetValue<int>() + 1;
                if (hp < hpBefore) current["hp_loss"] = true;
            }
            else current = null;
            immuneBefore = false;
            hpBefore = hp;
        }
        if (current != null) current["still_active_at_last_sample"] = true;
        return windows;
    }

    static bool TrialShot(JsonNode shot, int start) => shot["preexisting"]?.GetValue<bool>() != true
        && (shot["source"] == null || shot["source"].ToString() == "weapon") && shot["first_frame"].GetValue<int>() >= start;

    static JsonObject Ballistics(JsonNode trace, int start)
    {
        var shots = new JsonArray();
        var contacts = new JsonArray();
        foreach (var hit in trace["hits"].AsArray().Where(h => h["target_edge_tiles"] != null && h["frame"].GetValue<int>() >= start))
        {
            var contact = hit.DeepClone().AsObject();
            contact.Remove("hp_after");
            contacts.Add(contact);
        }
        if (trace["projectiles"] is JsonArray list)
        foreach (var shot in list)
        {
            if (!TrialShot(shot, start) || shot["path"] is not JsonArray { Count: > 0 } path) continue;
            double Distance(JsonNode point) => Math.Sqrt(Math.Pow(point["x"].GetValue<double>() - path[0]["x"].GetValue<double>(), 2)
                + Math.Pow(point["y"].GetValue<double>() - path[0]["y"].GetValue<double>(), 2));
            var row = new JsonObject { ["projectile"] = shot["projectile"]?.ToString() ?? "trial_type/" + shot["type"],
                ["observed_displacement_tiles"] = Math.Round((shot["max_displacement_px"]?.GetValue<double>() ?? path.Max(Distance)) / 16, 2),
                ["observed_owner_distance_tiles"] = Math.Round((shot["max_distance_pixels"]?.GetValue<double>() ?? 0) / 16, 2),
                ["observed_ticks"] = shot["last_frame"].GetValue<int>() - shot["first_frame"].GetValue<int>() + 1,
                ["hit_damage"] = new JsonArray(trace["hits"].AsArray().Where(h => shot["shot_id"] != null
                    ? JsonNode.DeepEquals(h["shot_id"], shot["shot_id"])
                    : h["projectile_identity"] != null && h["projectile_identity"].ToString() == shot["identity"].ToString())
                    .Select(h => h["damage"].DeepClone()).ToArray()) };
            foreach (string field in new[] { "initial_velocity", "last_velocity", "initial_tile_collision", "tile_collision_changed", "initial_penetrate", "extra_updates", "initial_time_left" })
                if (shot[field] != null) row[field] = shot[field].DeepClone();
            shots.Add(row);
        }
        var observed = new JsonObject { ["stats"] = trace["weapon_stats"]?.DeepClone(), ["observed_projectiles"] = shots, ["contacts"] = contacts };
        if (trace["observed_immunity"] is JsonArray windows)
        {
            var clean = new JsonArray();
            foreach (var window in windows)
            {
                int offset = window["start"].GetValue<int>() - start;
                if (offset < 0 || window["preexisting"] != null || window["hp_loss"] != null) continue;
                var relative = window.DeepClone();
                relative["start"] = offset;
                clean.Add(relative);
            }
            if (clean.Count > 0) observed["observed_immunity"] = clean;
        }
        return observed;
    }

    internal JsonObject BindCombat(string name, int revision, string observation, int cooldown, string effect, bool travel = false)
    {
        if (!Guid.TryParseExact(observation, "N", out _) || cooldown < 0 || string.IsNullOrWhiteSpace(effect) || effect.Length > 160)
            return new JsonObject { ["error"] = "provide observation_id, cooldown_ticks and usage (1-160 characters)" };
        string path = Path.Combine(directory, "..", "experiments", observation + ".json");
        if (!File.Exists(path)) return new JsonObject { ["error"] = "observation_not_found" };
        var trace = JsonNode.Parse(File.ReadAllText(path));
        var inputs = trace["inputs"].AsArray();
        static bool Held(JsonNode input) => input["use"].GetValue<bool>() || input["use_tile"].GetValue<bool>();
        var press = inputs.FirstOrDefault(Held);
        if (press?["weapon"] == null || press["rel_x"] == null)
            return new JsonObject { ["error"] = "repeat one weapon attack with act observe:true to capture weapon identity" };
        int start = press["frame"].GetValue<int>();
        bool secondary = press["use_tile"].GetValue<bool>();
        var release = inputs.SkipWhile(i => i != press).FirstOrDefault(i => !Held(i));
        int end = release?["frame"].GetValue<int>() ?? trace["ticks"].GetValue<int>() + 1;
        if (inputs.Any(i => i["weapon"]?.ToString() != press["weapon"].ToString() ||
                Held(i) && (i["use_tile"].GetValue<bool>() != secondary || i["use"].GetValue<bool>() == secondary ||
                i["frame"].GetValue<int>() >= end)) || end <= start || end - start > trace["sample_limit"].GetValue<int>())
            return new JsonObject { ["error"] = "observe a single continuous primary or secondary press" };
        var frames = trace["frames"].AsArray();
        var first = frames.FirstOrDefault(f => f["frame"].GetValue<int>() >= start);
        if (first == null || frames[^1]["frame"].GetValue<int>() < end - 1)
            return new JsonObject { ["error"] = "incomplete_observation" };
        float Delta(string axis) => frames[^1][axis].GetValue<float>() - first[axis].GetValue<float>();
        int damage = trace["hits"].AsArray().Where(h => h["frame"].GetValue<int>() >= start).Sum(h => h["damage"].GetValue<int>());
        if (damage == 0 && !trace["projectiles"].AsArray().Any(p => TrialShot(p, start))
            && Math.Abs(Delta("x")) + Math.Abs(Delta("y")) < 1)
            return new JsonObject { ["error"] = "no_observed_effect" };
        var move = new WeaponMove(name, revision, press["weapon"].ToString(), secondary, end - start, cooldown,
            press["rel_x"].GetValue<float>(), press["rel_y"].GetValue<float>(), Delta("x"), Delta("y"), damage, effect, observation,
            Hits: trace["hits"].AsArray().Where(h => h["frame"].GetValue<int>() >= start)
                .SelectMany(h => new[] { h["frame"].GetValue<int>() - start, h["damage"].GetValue<int>() }).ToArray());
        var other = trace["unattributed_target_strikes"]?.AsArray()
            .Where(h => h["frame"].GetValue<int>() >= start)
            .SelectMany(h => new[] { h["frame"].GetValue<int>() - start, h["npc"].GetValue<int>(), h["damage"].GetValue<int>() })
            .ToArray();
        return RegisterMove(move with { Travel = travel, UnattributedTargetStrikes = other, Ballistics = Ballistics(trace, start) });
    }

    internal static string Set(JsonArray gear) => string.Join("|", gear.Take(3).Select(n => n?.ToString()));

    internal JsonObject BindEquipment(JsonObject args, (JsonArray Gear, JsonObject Trial, string SavePath) live)
    {
        string id = args["observation_id"]?.ToString(), source = args["source"].ToString(), effect = args["usage"]?.ToString();
        int slot = args["equipment_slot"]?.GetValue<int>() ?? -1;
        int cooldown = args["cooldown_ticks"]?.GetValue<int>() ?? -1;
        if (string.IsNullOrWhiteSpace(effect) || effect.Length > 160 || id != "passive" && cooldown < 0)
            return new JsonObject { ["error"] = "need usage and active cooldown_ticks" };
        string Required(JsonArray gear) => source == "armor_set" ? Set(gear) : slot is >= 3 and <= 9 ? gear[slot]?.ToString() : null;
        string item = Required(live.Gear);
        if (string.IsNullOrEmpty(item) || item == "||") return new JsonObject { ["error"] = "equipment_missing" };
        string key = "passive";
        int hold = 0;
        if (id != "passive")
        {
            if (!Guid.TryParseExact(id, "N", out _)) return new JsonObject { ["error"] = "need_observation_id" };
            JsonObject trial = live.Trial;
            if (trial?["observation_id"]?.ToString() == id)
            {
                key = trial["key"].ToString();
                hold = trial["frames"].GetValue<int>();
            }
            else
            {
                string path = Path.Combine(live.SavePath, "TerraBlindAgent", "experiments", id + ".json");
                if (!File.Exists(path)) return new JsonObject { ["error"] = "repeat_equipment_trial" };
                trial = JsonNode.Parse(File.ReadAllText(path)).AsObject();
                var inputs = trial["inputs"].AsArray();
                var taps = inputs.Select(i => i["up"]?.GetValue<bool>() == true ? "up" :
                    i["down"]?.GetValue<bool>() == true ? "down" : "").ToArray();
                var edges = Enumerable.Range(0, taps.Length).Where(i => taps[i] != "" && (i == 0 || taps[i-1] == "")).ToArray();
                if (edges.Length != 2 || taps[edges[0]] != taps[edges[1]]) return new JsonObject { ["error"] = "need_double_tap" };
                key = taps[edges[0]];
                hold = inputs[edges[1]]["frame"].GetValue<int>() - inputs[edges[0]]["frame"].GetValue<int>();
                if (hold is < 2 or > 15) return new JsonObject { ["error"] = "invalid_double_tap_interval" };
            }
            if (trial["equipment"] is not JsonArray gear || Required(gear) != item)
                return new JsonObject { ["error"] = "equipment_changed" };
        }
        return RegisterMove(new WeaponMove(args["name"]?.ToString(), args["expected_revision"]?.GetValue<int>() ?? -1,
            item, false, hold, Math.Max(0, cooldown), 0, 0, 0, 0, 0, effect, id, source, key,
            Travel: args["travel"]?.GetValue<bool>() == true));
    }

    internal JsonObject RegisterMove(WeaponMove move)
    {
        lock (gate)
        {
            string name = move.Program;
            int revision = move.Revision;
            if (!ValidProgramName(name) || revision <= 0)
                return new JsonObject { ["error"] = "program_revision_conflict",
                    ["recovery"] = "Save a named program first. Bind with its exact name and positive expected_revision from save or get." };
            var entry = Get(name, false);
            if (entry["revision"].GetValue<int>() != revision)
                return new JsonObject { ["error"] = "program_revision_conflict" };
            var moves = (entry["combat"] ??= new JsonObject()).AsObject();
            string key = move.Source == "weapon" ? move.Secondary ? "secondary" : "primary" : move.Source + "/" + move.Key;
            moves[key] = JsonSerializer.SerializeToNode(move);
            WriteProgram(FilePath(name), entry);
            return new JsonObject { ["registered"] = moves[key].DeepClone() };
        }
    }

    internal WeaponMove[] CombatMoves(string weapon = null)
    {
        lock (gate)
        {
            if (!Directory.Exists(directory)) return Array.Empty<WeaponMove>();
            var result = new System.Collections.Generic.List<WeaponMove>();
            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var entry = Get(Path.GetFileNameWithoutExtension(file), false);
                if (entry["combat"] is not JsonObject moves) continue;
                foreach (var pair in moves)
                    if (pair.Value.Deserialize<WeaponMove>() is { } move && move.Revision == entry["revision"].GetValue<int>()
                        && (weapon == null || move.Weapon == weapon))
                    {
                        if (move.Source == "weapon" && move.Ballistics == null && Guid.TryParseExact(move.Observation, "N", out _))
                        {
                            string path = Path.Combine(directory, "..", "experiments", move.Observation + ".json");
                            if (File.Exists(path))
                            {
                                var trace = JsonNode.Parse(File.ReadAllText(path));
                                var press = trace["inputs"].AsArray().FirstOrDefault(i => i["weapon"]?.ToString() == move.Weapon &&
                                    i[move.Secondary ? "use_tile" : "use"]?.GetValue<bool>() == true);
                                if (press != null) move = move with { Ballistics = Ballistics(trace, press["frame"].GetValue<int>()) };
                            }
                        }
                        result.Add(move);
                    }
            }
            return result.ToArray();
        }
    }

    public JsonObject Get(string name, bool includeRuntime = true)
    {
        lock (gate)
        {
            string path = FilePath(name);
            if (File.Exists(path))
            {
                var entry = JsonNode.Parse(File.ReadAllText(path)).AsObject();
                entry["callable"] = true;
                string runtime = Path.Combine(directory, "runtime", name + ".json");
                if (includeRuntime && File.Exists(runtime)) entry["runtime"] = JsonNode.Parse(File.ReadAllText(runtime));
                return entry;
            }
            if (Templates.Contains(name) || BuiltIns.Contains(name))
            {
                var example = Example(name);
                example["found"] = true; example["revision"] = 0; example["template"] = true;
                example["validation"] = "example_not_live_verified";
                return example;
            }
            return new JsonObject { ["name"] = name, ["revision"] = 0, ["found"] = false };
        }
    }

    public JsonObject GetRevision(string name, int revision)
    {
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        lock (gate)
        {
            var current = Get(name);
            if (current["found"].GetValue<bool>() && current["revision"].GetValue<int>() == revision) return current;
            if (revision == 0 && (Templates.Contains(name) || BuiltIns.Contains(name))) return Example(name);
            string path = RevisionPath(name, revision);
            if (!File.Exists(path)) return new JsonObject { ["name"] = name, ["found"] = false, ["revision"] = revision };
            var entry = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            entry["archived"] = true;
            entry["callable"] = false;
            if (current["runtime"] is JsonArray runtime)
                entry["runtime"] = runtime.FirstOrDefault(version => version["revision"].GetValue<int>() == revision)?.DeepClone();
            return entry;
        }
    }

    string RevisionPath(string name, int revision) => Path.Combine(directory, "revisions", name, revision + ".json");

    public JsonObject Restore(string name, int revision, int expectedRevision)
    {
        if (revision < 1) throw new ArgumentOutOfRangeException(nameof(revision));
        lock (gate)
        {
            var source = GetRevision(name, revision);
            if (source["found"]?.GetValue<bool>() != true)
                return new JsonObject { ["error"] = "program_revision_not_found", ["name"] = name, ["revision"] = revision };
            var result = Save(name, source["code"].GetValue<string>(), expectedRevision, revision, source["usage"]?.ToString());
            result.Remove("code");
            return result;
        }
    }

    public JsonArray List()
    {
        lock (gate)
        {
            var saved = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json").Select(Path.GetFileNameWithoutExtension) : Enumerable.Empty<string>();
            return new JsonArray(Templates.Concat(BuiltIns).Concat(saved).Distinct().OrderBy(name => name)
                .Select(name =>
                {
                    var entry = Get(name); entry.Remove("code");
                    string history = Path.GetDirectoryName(RevisionPath(name, 0));
                    if (Directory.Exists(history))
                        entry["archived_revisions"] = new JsonArray(Directory.EnumerateFiles(history, "*.json")
                            .Select(path => int.TryParse(Path.GetFileNameWithoutExtension(path), out int revision) ? revision : 0)
                            .Where(revision => revision > 0).OrderDescending()
                            .Select(revision => (JsonNode)JsonValue.Create(revision)).ToArray());
                    if (entry["runtime"] is JsonArray versions)
                    {
                        entry["runtime"] = versions.LastOrDefault(v => v["revision"]?.ToString() == entry["revision"]?.ToString())?.DeepClone();
                        entry["runtime"]?.AsObject().Remove("recent");
                        entry["runtime"]?.AsObject().Remove("motions");
                    }
                    return (JsonNode)entry;
                }).ToArray());
        }
    }

    public JsonArray Callable()
    {
        lock (gate)
            return new JsonArray(BuiltIns.Concat(Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*.json").Select(Path.GetFileNameWithoutExtension)
                : Enumerable.Empty<string>()).Distinct().OrderBy(name => name)
                .Select(name =>
                {
                    var program = Get(name, includeRuntime: false);
                    if (program["revision"].GetValue<int>() > 0 && BuiltIns.Contains(name))
                        program["builtin_code"] = Example(name)["code"].DeepClone();
                    return (JsonNode)program;
                }).ToArray());
    }

    internal static bool MovementOnly(string tool, JsonObject args) => tool == "get_state"
        || tool == "act" && args.All(p => p.Key is "steps" or "timeout_frames" or "observe")
        && args["steps"] is JsonArray { Count: > 0 } steps && steps.All(s => s is JsonObject step
            && step.All(p => p.Key is "keys" or "until" or "when" or "invariant")
            && (step["keys"] == null || step["keys"] is JsonArray keys
                && keys.All(k => k?.ToString() is "left" or "right" or "up" or "down" or "jump")));

    internal static JsonObject MeasuredMotion(JsonObject result, JsonNode input)
    {
        if (result?["outcome"]?.ToString() != "done" || result["motion_delta"] is not JsonObject delta) return null;
        double dx = delta["dx"].Deserialize<double>(), dy = delta["dy"].Deserialize<double>();
        if (dx == 0 && dy == 0) return null;
        var motion = delta.DeepClone().AsObject();
        motion["args"] = input?.DeepClone() ?? new JsonObject();
        if (result["frames"] is JsonValue count && count.TryGetValue<int>(out var frames) && frames > 0)
        {
            motion["frames"] = frames;
            motion["avg_px_per_frame"] = new JsonArray(Math.Round(dx / frames, 2), Math.Round(dy / frames, 2));
        }
        if (result["player"]?["vel"] is JsonArray velocity) motion["exit_velocity"] = velocity.DeepClone();
        if (result["observation"]?["apex"] is JsonObject apex) motion["apex"] = apex.DeepClone();
        return motion;
    }

    internal JsonArray SavedIndex(bool includeMoves = false)
    {
        var index = new JsonArray();
        lock (gate)
        {
            if (!Directory.Exists(directory)) return index;
            foreach (string file in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal))
            {
                var entry = Get(Path.GetFileNameWithoutExtension(file));
                var row = new JsonObject { ["name"] = entry["name"].DeepClone(), ["revision"] = entry["revision"].DeepClone() };
                if (entry["combat"] is JsonObject combat)
                {
                    var summary = combat.DeepClone().AsObject();
                    foreach (var move in summary) move.Value.AsObject().Remove("Ballistics");
                    row["combat"] = summary;
                }
                if (entry["usage"] != null) row["usage"] = entry["usage"].DeepClone();
                if (entry["runtime"] is JsonArray history)
                {
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(entry["code"].ToString())));
                    var stats = history.FirstOrDefault(v => JsonNode.DeepEquals(v["revision"], entry["revision"])
                        && v["source_sha256"]?.ToString() == hash);
                    if (stats != null)
                    {
                        row["calls"] = stats["calls"]?.DeepClone();
                        row["tool_failures"] = stats["calls_with_tool_failure"]?.DeepClone();
                        if (stats["recent"] is JsonArray { Count: > 0 } recent)
                        {
                            var last = recent[^1];
                            if (includeMoves && (stats["motions"] is JsonArray { Count: > 0 } || last["motion"] != null))
                            {
                                row["motions"] = stats["motions"]?.DeepClone() ?? RecentMotions(recent);
                                row["hash"] = hash;
                            }
                            row["last"] = last["status"]?.DeepClone();
                            if (last["result"] is JsonObject result)
                                foreach (string field in new[] { "ok", "status", "outcome", "error" })
                                    if (result[field] != null) row["last_" + field] = result[field].DeepClone();
                        }
                    }
                }
                index.Add(row);
            }
        }
        return index;
    }

    internal JsonObject FollowExperience(JsonObject travel)
    {
        static string Key(JsonNode variant) => variant == null ? "follow" :
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(variant.ToJsonString())));
        static double Number(JsonNode n) => n?.GetValue<double>() ?? 0;
        var entry = travel["entry"];
        static string[] Rows(JsonNode rows) => rows.AsArray().Select(r => r.ToString().Replace('*', '.')).ToArray();
        static string[] Tiles(JsonNode scene) => Rows(scene["ahead"]);
        static string Profile(string[] rows) => string.Join("/", rows.Select(row =>
            new string(row.Where((c, i) => i == 0 || c != row[i - 1]).ToArray())));
        var tiles = entry == null ? Array.Empty<string>() : Tiles(entry);
        var profile = Profile(tiles);
        int Differences(string[] other)
        {
            int mismatch = 0;
            for (int y = 0; y < Math.Max(tiles.Length, other.Length); y++)
            {
                var a = y < tiles.Length ? tiles[y] : "";
                var b = y < other.Length ? other[y] : "";
                mismatch += Math.Abs(a.Length - b.Length);
                for (int x = 0; x < Math.Min(a.Length, b.Length); x++)
                    if (a[x] != b[x]) mismatch++;
            }
            return mismatch;
        }
        int cells = Math.Max(1, tiles.Sum(row => row.Length));
        double Distance(JsonNode sample)
        {
            var prior = sample["entry"];
            var other = Tiles(prior);
            return Math.Abs(Number(entry["vx"]) - Number(prior["vx"]))
                + Math.Abs(Number(entry["vy"]) - Number(prior["vy"]))
                + Math.Abs(Number(entry["leader_vx"]) - Number(prior["leader_vx"]))
                + (Math.Abs(Number(entry["leader_dy"]) - Number(prior["leader_dy"]))
                    + Math.Abs(Number(entry["gap_px"]) - Number(prior["gap_px"]))) / Number(sample["frames"])
                + Differences(other) / (double)cells;
        }
        var path = Path.Combine(directory, "experience", "follow.json");
        lock (gate)
        {
            var history = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)).AsArray() : new JsonArray();
            var samples = travel["samples"].AsArray();
            foreach (var sample in samples)
            {
                var key = Key(sample["variant"]);
                var row = new JsonObject { ["key"] = key };
                foreach (string field in new[] { "entry", "frames", "travel_px", "progress_px", "gap_before_px", "gap_after_px", "hp_change", "actual_move", "launch_ahead", "finish" })
                    row[field] = sample[field]?.DeepClone();
                if (sample["launch_prediction"] != null) row["launch_prediction"] = sample["launch_prediction"].DeepClone();
                history.Add(row);
                var oldest = history.Reverse().Where(r => r["key"].ToString() == key).Skip(32).FirstOrDefault();
                if (oldest != null) history.Remove(oldest);
                if (history.Count > 256) history.RemoveAt(0);
            }
            if (samples.Count > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path + ".tmp", history.ToJsonString());
                File.Move(path + ".tmp", path, true);
            }
            var experience = new JsonObject();
            if (travel["variants"] is not JsonObject variants) return experience;
            variants["follow"] = null;
            foreach (var (id, variant) in variants)
            {
                var key = Key(variant);
                var records = history.Reverse().Where(r => r["key"].ToString() == key && Number(r["frames"]) > 0
                    && r["entry"]?["gap_px"] != null).ToArray();
                static bool Interrupted(JsonNode r) => r["actual_move"]?["interrupted"]?.GetValue<bool>() == true;
                var trips = records.Where(r => !Interrupted(r)).ToArray();
                var stopped = records.FirstOrDefault(Interrupted);
                var partialMove = stopped == null ? null : new JsonObject
                {
                    ["motion_until_release"] = stopped["actual_move"].DeepClone(),
                    ["finish"] = stopped["finish"]?.DeepClone(),
                    ["hp_change"] = stopped["hp_change"]?.DeepClone()
                };
                var matches = trips.Where(r => JsonNode.DeepEquals(entry["ground"], r["entry"]["ground"])).ToArray();
                var last = variant == null ? null : trips.FirstOrDefault(r => r["finish"] != null && r["travel_px"]?["dx"] != null);
                var lastTrip = last == null ? null : new JsonObject
                {
                    ["frames"] = last["frames"].DeepClone(), ["travel_px"] = last["travel_px"].DeepClone(),
                    ["gap_before_px"] = last["gap_before_px"]?.DeepClone(), ["gap_after_px"] = last["gap_after_px"]?.DeepClone(),
                    ["finish"] = last["finish"].DeepClone(), ["started_grounded"] = last["entry"]["ground"]?.DeepClone(),
                    ["same_profile"] = Profile(Tiles(last["entry"])) == profile,
                    ["hp_change"] = last["hp_change"]?.DeepClone(), ["timeout"] = last["actual_move"]?["timeout"]?.DeepClone()
                };
                JsonArray afterLanding = null;
                if (variant != null && entry["ground"]?.GetValue<bool>() == false)
                {
                    var grounded = trips.Where(r => r["entry"]["ground"]?.GetValue<bool>() == true
                        && r["actual_move"] != null && r["gap_before_px"] != null && r["gap_after_px"] != null
                        && Math.Sign(Number(entry["leader_vx"])) == Math.Sign(Number(r["entry"]["leader_vx"])))
                        .OrderBy(Distance).Take(3).ToArray();
                    if (grounded.Length > 0)
                    {
                        afterLanding = new JsonArray();
                        foreach (var r in grounded)
                            afterLanding.Add(new JsonObject {
                                ["ahead"] = (r["launch_ahead"] ?? r["entry"]["ahead"]).DeepClone(),
                                ["dx"] = r["actual_move"]["dx"]?.DeepClone(), ["dy"] = r["actual_move"]["dy"]?.DeepClone(),
                                ["move_ticks"] = r["actual_move"]["frames"]?.DeepClone(),
                                ["travel_px"] = r["travel_px"]?.DeepClone(), ["total_ticks"] = r["frames"].DeepClone(),
                                ["finish"] = r["finish"]?.DeepClone(),
                                ["timeout"] = r["actual_move"]["timeout"]?.DeepClone(), ["unmet"] = r["actual_move"]["unmet"]?.DeepClone(),
                                ["gap_before_px"] = r["gap_before_px"].DeepClone(), ["gap_after_px"] = r["gap_after_px"].DeepClone(),
                                ["hp_change"] = r["hp_change"]?.DeepClone()
                            });
                    }
                }
                var group = matches.Where(r => Math.Sign(Number(entry["leader_vx"])) == Math.Sign(Number(r["entry"]["leader_vx"])))
                    .GroupBy(r => Profile(Tiles(r["entry"])))
                    .OrderByDescending(g => g.Key == profile).ThenBy(g => g.Min(Distance)).FirstOrDefault();
                var closest = matches.Where(r => r["actual_move"] != null && r["launch_ahead"] != null)
                    .OrderByDescending(r => Profile(Rows(r["launch_ahead"])) == profile)
                    .ThenBy(r => Differences(Rows(r["launch_ahead"]))).ThenBy(Distance).FirstOrDefault();
                var terrainExample = closest == null ? null : new JsonObject
                {
                    ["ahead"] = closest["launch_ahead"].DeepClone(), ["motion"] = closest["actual_move"].DeepClone(),
                    ["same_profile"] = Profile(Rows(closest["launch_ahead"])) == profile,
                    ["trip"] = closest["progress_px"] == null ? null : new JsonObject
                    {
                        ["total_ticks"] = closest["frames"].DeepClone(),
                        ["travel_px"] = closest["travel_px"]?.DeepClone(),
                        ["finish"] = closest["finish"]?.DeepClone(),
                        ["approach"] = Math.Round(Number(closest["progress_px"]) / Number(closest["frames"]), 2),
                        ["gap_before_px"] = closest["gap_before_px"]?.DeepClone(),
                        ["gap_after_px"] = closest["gap_after_px"]?.DeepClone()
                    }
                };
                if (terrainExample != null)
                {
                    var bySource = new JsonObject();
                    foreach (string source in new[] { "demonstration", "closest_launch", "full_trip" })
                    {
                        var errors = matches.Select(r => r["launch_prediction"]?[source]?["abs_error_px"])
                            .Where(e => e != null).Select(Number).ToArray();
                        if (errors.Length > 0)
                            bySource[source] = new JsonObject { ["samples"] = errors.Length,
                                ["mean_abs"] = Math.Round(errors.Average(), 1), ["max_abs"] = errors.Max() };
                    }
                    if (bySource.Count > 0) terrainExample["prior_dx_error_px"] = bySource;
                }
                if (group == null)
                {
                    if (terrainExample != null || afterLanding != null || lastTrip != null || partialMove != null)
                        experience[id] = new JsonObject { ["closest_launch_terrain"] = terrainExample, ["after_landing"] = afterLanding,
                            ["last_recorded_trip"] = lastTrip, ["last_leader_stop"] = partialMove };
                    continue;
                }
                var near = group.OrderBy(Distance).Take(3).ToArray();
                double ticks = near.Sum(r => Number(r["frames"]));
                double Closed(JsonNode r) => Number(r["gap_before_px"]) - Number(r["gap_after_px"]);
                double closing = near.Sum(Closed) / ticks;
                experience[id] = new JsonObject
                {
                    ["same_profile"] = group.Key == profile,
                    ["after_landing"] = afterLanding,
                    ["samples"] = near.Length, ["ticks"] = ticks, ["nearest"] = near[0]["entry"].DeepClone(),
                    ["timeouts"] = near.Count(r => r["actual_move"]?["timeout"]?.GetValue<bool>() == true),
                    ["nearest_move"] = near[0]["actual_move"]?.DeepClone(),
                    ["nearest_finish"] = near[0]["finish"]?.DeepClone(),
                    ["last_recorded_trip"] = lastTrip,
                    ["last_leader_stop"] = partialMove,
                    ["closest_launch_terrain"] = terrainExample,
                    ["approach"] = Math.Round(near.Sum(r => Number(r["progress_px"])) / ticks, 2),
                    ["closing"] = Math.Round(closing, 2),
                    ["hp_lost"] = near.Sum(r => Math.Max(0, -Number(r["hp_change"])))
                };
                if (variant == null)
                {
                    bool same = group.Key == profile;
                    var pool = same ? group.AsEnumerable() : matches.Where(r => entry["leader_input"] != null
                        && JsonNode.DeepEquals(entry["leader_input"], r["entry"]["leader_input"]));
                    var measured = pool.Where(r => r["travel_px"]?["dx"] != null && Math.Abs(Number(r["entry"]["direction"])) == 1)
                        .OrderBy(Distance).Take(3).ToArray();
                    if (measured.Length > 0)
                        experience[id][same ? "forward_px_per_tick" : "estimated_forward_px_per_tick"] = measured.Sum(r => Number(r["travel_px"]["dx"]) * Number(r["entry"]["direction"]))
                            / measured.Sum(r => Number(r["frames"]));
                }
            }
            return experience;
        }
    }

    internal JsonArray LearnedFollowSkills()
    {
        lock (gate)
        {
            var skills = new JsonArray();
            if (!Directory.Exists(directory)) return skills;
            foreach (string file in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal))
            {
                var entry = Get(Path.GetFileNameWithoutExtension(file));
                if (entry["runtime"] is not JsonArray versions) continue;
                string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(entry["code"].ToString())));
                var verified = versions.FirstOrDefault(version => version["revision"]?.ToString() == entry["revision"].ToString()
                    && version["source_sha256"]?.ToString() == hash);
                if (entry["usage"] != null && verified?["recent"] is JsonArray recent)
                    foreach (var motion in verified["motions"]?.AsArray() ?? RecentMotions(recent))
                        skills.Add(new JsonObject { ["name"] = entry["name"].DeepClone(), ["revision"] = entry["revision"].DeepClone(),
                            ["effect"] = "motion", ["usage"] = entry["usage"].DeepClone(), ["hash"] = hash, ["motion"] = motion.DeepClone() });
                if (verified?["accepts_rail_anchor"]?.GetValue<bool>() != true || verified["rail_boost_evidence"] is not JsonObject evidence) continue;
                skills.Add(new JsonObject { ["name"] = entry["name"].DeepClone(), ["revision"] = entry["revision"].DeepClone(),
                    ["effect"] = "rail_boost", ["measured_boost"] = new JsonObject
                    {
                        ["vx_before"] = evidence["vx_before"]?.DeepClone(),
                        ["vx_after"] = evidence["vx_after"]?.DeepClone()
                    } });
            }
            return skills;
        }
    }

    static JsonArray RecentMotions(JsonArray recent)
    {
        var moves = new JsonArray();
        foreach (var sample in recent.Reverse())
        {
            if (sample["motion"] is not JsonObject motion) break;
            if (!moves.Any(m => JsonNode.DeepEquals(m["args"], motion["args"])))
                moves.Add(motion.DeepClone());
        }
        return moves;
    }

    internal static bool SuccessfulCall(JsonObject call) => call["status"]?.ToString() == "returned"
        && call["last_failure"] == null && call["result"]?["error"] == null
        && call["result"]?["ok"]?.GetValue<bool>() != false && call["result"]?["done"]?.GetValue<bool>() != false
        && call["result"]?["status"]?.ToString() is not ("failed" or "needs_review");

    public void RecordCalls(JsonArray calls, string world)
    {
        lock (gate)
        {
            foreach (var group in calls.GroupBy(call => call["name"].ToString()))
            {
                if (!File.Exists(FilePath(group.Key))) continue;
                string folder = Path.Combine(directory, "runtime"), path = Path.Combine(folder, group.Key + ".json");
                var versions = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)).AsArray() : new JsonArray();
                foreach (var call in group)
                {
                    var version = versions.FirstOrDefault(v => v["revision"]?.ToString() == call["revision"]?.ToString()
                        && v["source_sha256"]?.ToString() == call["source_sha256"]?.ToString())?.AsObject();
                    if (version == null)
                    {
                        version = new JsonObject { ["revision"] = call["revision"].DeepClone(),
                            ["source_sha256"] = call["source_sha256"].DeepClone(), ["calls"] = 0, ["returned"] = 0,
                            ["interrupted"] = 0, ["review_returns"] = 0, ["calls_with_tool_failure"] = 0,
                            ["total_elapsed_ms"] = 0L, ["recent"] = new JsonArray() };
                        versions.Add(version);
                    }
                    version["calls"] = version["calls"].GetValue<int>() + 1;
                    string status = call["status"].ToString();
                    if (status is "returned" or "interrupted") version[status] = version[status].GetValue<int>() + 1;
                    if (status == "returned" && call["rail_boost_evidence"] is JsonObject evidence)
                    {
                        version["rail_boost_evidence"] = evidence.DeepClone();
                        if (call["input"] is JsonObject input && input.Count == 2
                            && input["x"] != null && input["y"] != null
                            && JsonNode.DeepEquals(input["x"], evidence["x"]) && JsonNode.DeepEquals(input["y"], evidence["y"]))
                            version["accepts_rail_anchor"] = true;
                    }
                    if (call["result"]?["status"]?.ToString() == "needs_review")
                        version["review_returns"] = version["review_returns"].GetValue<int>() + 1;
                    if (call["last_failure"] != null)
                        version["calls_with_tool_failure"] = version["calls_with_tool_failure"].GetValue<int>() + 1;
                    version["total_elapsed_ms"] = version["total_elapsed_ms"].GetValue<long>() + call["elapsed_ms"].GetValue<long>();
                    var sample = new JsonObject { ["utc"] = DateTime.UtcNow.ToString("O"), ["world"] = world };
                    foreach (string field in new[] { "status", "elapsed_ms", "tool_calls", "result", "last_failure" })
                        if (call[field] != null) sample[field] = call[field].DeepClone();
                    var recent = version["recent"].AsArray();
                    bool replay = call["motion_replay"] != null;
                    bool success = SuccessfulCall(call.AsObject());
                    bool skipped = replay && status == "returned" && call["motion"] == null
                        && (call["motion_not_started"]?.GetValue<bool>() == true
                            || call["motion_attempted"]?.GetValue<bool>() != true && call["last_failure"] == null && call["result"]?["error"] == null);
                    if (skipped) sample["motion_skipped"] = true;
                    if (version["motions"] == null && recent.LastOrDefault()?["motion"] != null)
                        version["motions"] = RecentMotions(recent);
                    if (call["motion_interrupted"] != null) sample["motion_interrupted"] = true;
                    else if (call["motion_timeout"] != null) sample["motion_timeout"] = true;
                    else if (!skipped && (call["motion"] != null || replay || !success))
                    {
                        var moves = version["motions"]?.AsArray() ?? new JsonArray();
                        var args = call["motion"]?["args"] ?? call["input"];
                        var previous = moves.FirstOrDefault(m => JsonNode.DeepEquals(m["args"], args));
                        if (args == null && !success) moves.Clear();
                        static int Direction(JsonNode m) => Math.Sign(m["dx"].Deserialize<double>());
                        if (replay && previous != null && call["motion"] is JsonObject measured
                            && Direction(previous) == Direction(measured) && status == "returned"
                            && call["last_failure"] == null && call["result"]?["error"] == null
                            && (call["result"]?["ok"]?.GetValue<bool>() == false || call["result"]?["done"]?.GetValue<bool>() == false))
                            sample["failed_motion_check"] = measured.DeepClone();
                        else if (previous != null) moves.Remove(previous);
                        if (success && call["motion"] is JsonObject motion
                            && (!replay || previous != null && Direction(previous) == Direction(motion)))
                        {
                            sample["motion"] = motion.DeepClone();
                            var saved = motion.DeepClone();
                            if (replay) saved["demonstration"] = (previous["demonstration"] ?? previous).DeepClone();
                            moves.Insert(0, saved);
                            if (moves.Count > 4) moves.RemoveAt(4);
                        }
                        if (moves.Count > 0) version["motions"] = moves;
                        else version.Remove("motions");
                    }
                    recent.Add(sample);
                    while (recent.Count > 4) recent.RemoveAt(0);
                }
                while (versions.Count > 6) versions.RemoveAt(0);
                Directory.CreateDirectory(folder);
                File.WriteAllText(path + ".tmp", versions.ToJsonString());
                File.Move(path + ".tmp", path, true);
            }
        }
    }

    public JsonObject Save(string name, string code, int expectedRevision, int? restoredFromRevision = null, string usage = null)
    {
        if (usage?.Length > 160) throw new ArgumentException("usage must be at most 160 characters.");
        if (string.IsNullOrWhiteSpace(code) || code.Length > 16000)
            throw new ArgumentException("code必须是1..16000字符的JavaScript函数体。");
        lock (gate)
        {
            var previous = Get(name, includeRuntime: false);
            int revision = previous["revision"].GetValue<int>();
            if (revision != expectedRevision)
                return new JsonObject { ["error"] = "program_revision_conflict", ["name"] = name,
                    ["expected_revision"] = expectedRevision, ["revision"] = revision };
            if (previous["template"]?.GetValue<bool>() != true && previous["code"]?.ToString() == code)
            {
                if (usage != null && usage != previous["usage"]?.ToString())
                {
                    if (string.IsNullOrWhiteSpace(usage)) previous.Remove("usage");
                    else previous["usage"] = usage;
                    WriteProgram(FilePath(name), previous);
                }
                previous["unchanged"] = true;
                return previous;
            }
            try
            {
                string wrapped = FunctionSource(code);
                Jint.Engine.PrepareScript(wrapped);
                var script = new Acornima.Parser().ParseScript(wrapped);
                var function = (Acornima.Ast.FunctionExpression)((Acornima.Ast.ExpressionStatement)script.Body[0]).Expression;
                static bool Uncalled(Acornima.Ast.Node node) => node is Acornima.Ast.FunctionDeclaration
                    or Acornima.Ast.ExpressionStatement { Expression: Acornima.Ast.ArrowFunctionExpression or Acornima.Ast.FunctionExpression };
                if (function.Body.Body.Any(Uncalled)
                    && function.Body.Body.All(node => Uncalled(node) || node is Acornima.Ast.EmptyStatement))
                    return new JsonObject { ["error"] = "program_missing_invocation", ["name"] = name, ["revision"] = revision,
                        ["detail"] = "源码仅声明函数，没有执行它们。宿主执行的是函数体，不会自动调用main。",
                        ["hint"] = "直接提交函数体，去掉外层 (input)=>{...} 包装，input 已提供。命名函数需显式调用，例如 return main(input);。原版本未修改。" };
            }
            catch (Jint.ScriptPreparationException failure) when (failure.InnerException is Acornima.ParseErrorException)
            {
                var error = (Acornima.ParseErrorException)failure.InnerException;
                return new JsonObject { ["error"] = "program_invalid_syntax", ["name"] = name, ["revision"] = revision,
                    ["line"] = Math.Max(1, error.LineNumber - 1), ["column"] = error.Column,
                    ["detail"] = error.Message, ["hint"] = "使用同步JavaScript函数体和tool()；不支持顶层await。原版本未修改。" };
            }
            var saved = new JsonObject { ["name"] = name, ["found"] = true, ["revision"] = revision + 1, ["code"] = code };
            if (!string.IsNullOrWhiteSpace(usage)) saved["usage"] = usage;
            if (restoredFromRevision is int restored) saved["restored_from_revision"] = restored;
            Directory.CreateDirectory(directory);
            string path = FilePath(name);
            if (File.Exists(path))
            {
                string archive = RevisionPath(name, revision);
                Directory.CreateDirectory(Path.GetDirectoryName(archive));
                if (!File.Exists(archive))
                {
                    File.Copy(path, archive + ".tmp", overwrite: true);
                    File.Move(archive + ".tmp", archive);
                }
            }
            WriteProgram(path, saved);
            return saved;
        }
    }

    static void WriteProgram(string path, JsonObject program)
    {
        File.WriteAllText(path + ".tmp", program.ToJsonString());
        File.Move(path + ".tmp", path, true);
        CombatVersion++;
    }

    public JsonObject Patch(string name, string oldText, string newText, int expectedRevision, string usage = null)
    {
        if (string.IsNullOrEmpty(oldText) || newText == null) throw new ArgumentException("patch需要非空old_text和new_text。");
        lock (gate)
        {
            var previous = Get(name, includeRuntime: false);
            int revision = previous["revision"].GetValue<int>();
            if (revision != expectedRevision)
                return new JsonObject { ["error"] = "program_revision_conflict", ["name"] = name, ["revision"] = revision };
            string code = previous["code"]?.GetValue<string>();
            int start = code?.IndexOf(oldText, StringComparison.Ordinal) ?? -1;
            if (start < 0 || code.IndexOf(oldText, start + 1, StringComparison.Ordinal) >= 0)
                return new JsonObject { ["error"] = "program_patch_not_unique", ["name"] = name, ["revision"] = revision };
            return Save(name, code[..start] + newText + code[(start + oldText.Length)..], expectedRevision, usage: usage);
        }
    }
}
