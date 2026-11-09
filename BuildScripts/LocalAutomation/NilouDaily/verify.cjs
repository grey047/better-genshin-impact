const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const path = require('node:path');
const read = name => fs.readFileSync(path.join(__dirname, name), 'utf8');
const actualPlan = JSON.parse(read('plan.json'));
const planner = vm.runInNewContext(read('planner.js'));
const roster = ['八重神子', '奥黛塔', '钟离', '七七'];
const uid = '611767492';

function fixture(options = {}) {
    const plan = {...actualPlan, requiredDropUnits: options.target || 10};
    const progress = {planId:plan.id, uid, phase:'boss', collectedUnits:0, ...options.progress};
    const data = {'progress.json':JSON.stringify(progress), 'plan.json':JSON.stringify(plan)};
    const calls = [];
    let scan = 0;
    const fight = {StrategyName:'previous', GuardianAvatar:'previous', GuardianCombatSkip:true, SeekEnemyEnabled:false};
    const context = {
        settings:{requiredUid:uid,partyName:'妮露养成',expectedCharacters:roster.join(','),
            singleBossTrial:options.singleBossTrial === true,inventoryOnlyTrial:options.inventoryOnlyTrial === true},
        file:{
            readTextSync:name => data[name] ?? read(name),
            writeTextSync:(name,value) => {data[name]=value;return true;}
        },
        genshin:{returnMainUi:async()=>{},uid:async()=>options.uid||uid,
            switchParty:async()=>options.switchSuccess!==false,clearPartyCache:()=>{}},
        sleep:async()=>{},getAvatars:()=>options.roster||roster,
        log:{info(){},warn(){},error(){}},
        SoloTask:function(name,config){this.name=name;this.config=config;},
        AutoBossParam:function(){},
        AutoLeyLineOutcropParam:function(count,country,type){
            this.Count=count;this.Country=country;this.LeyLineOutcropType=type;this.FightConfig=fight;
        },
        dispatcher:{
            runTask:async task=>{
                assert.equal(task.name,'CountInventoryItem');
                assert.equal(task.config.stopByItemSort,false);
                calls.push('scan');
                if(options.scanError&&(options.repeatedScanError||calls.filter(c=>c==='scan').length===1))throw Error(options.scanError);
                const snapshots=options.snapshots||[[4,2,4,2],[4,2,4,2],[2,undefined,6,2],[2,undefined,6,2]];
                const values=snapshots[Math.min(scan++,snapshots.length-1)];
                return Object.fromEntries(plan.materials.map((item,index)=>[item.name,values[index]]));
            },
            runAutoBossTask:async param=>{
                calls.push('boss');
                assert.equal(param.BossName,'水形幻人');
                assert.equal(param.TeamName,'');
                assert.equal(param.RunCount,1);
                assert.equal(param.UseFragileResin,false);
                assert.equal(param.UseTransientResin,false);
                assert.equal(param.ReviveRetryCount,0);
                if(options.bossError)throw Error('boss interrupted');
                return {Count:options.rewardKinds??2};
            },
            runAutoLeyLineOutcropTask:async param=>{
                calls.push('leyline');
                assert.equal(param.Country,'挪德卡莱');
                assert.equal(param.LeyLineOutcropType,'启示之花');
                assert.equal(param.IsGoToSynthesizer,false);
                assert.equal(param.UseFragileResin,false);
                assert.equal(param.UseTransientResin,false);
                if(options.leylineError)throw Error('leyline interrupted');
            }
        }
    };
    return {calls,data,fight,run:()=>vm.runInNewContext(read('main.js'),context)};
}

(async()=>{
    assert.equal(planner.units([0,0,0,4]),108);
    assert.equal(planner.units([2,0,6,2])-planner.units([4,2,4,2]),10);
    for(const options of [{uid:'611966523'},{switchSuccess:false},{roster:['八重神子','纳西妲','钟离','七七']}]){
        const f=fixture(options);await assert.rejects(f.run());assert.deepEqual(f.calls,[]);
    }
    for(const snapshots of [[[0,0,-2,2]],[[]],[[4,2,4,2],[4,3,4,2]]]){
        const f=fixture({snapshots});await assert.rejects(f.run());assert.equal(f.calls.includes('boss'),false);
    }
    const happy=fixture();await happy.run();
    assert.deepEqual(happy.calls,['scan','scan','boss','scan','scan','leyline']);
    assert.equal(JSON.parse(happy.data['progress.json']).collectedUnits,10);
    assert.equal(JSON.parse(happy.data['progress.json']).phase,'leyline');
    assert.equal(happy.fight.StrategyName,'previous');
    const resumed=fixture({progress:JSON.parse(happy.data['progress.json'])});await resumed.run();
    assert.deepEqual(resumed.calls,['leyline']);
    const spentBetweenRuns=fixture({progress:{collectedUnits:5},snapshots:[[0,0,1,1],[0,0,1,1],[5,0,1,1],[5,0,1,1]]});
    await spentBetweenRuns.run();
    assert.equal(JSON.parse(spentBetweenRuns.data['progress.json']).collectedUnits,10);
    const trial=fixture({singleBossTrial:true,target:106});await trial.run();
    assert.equal(trial.calls.filter(c=>c==='boss').length,1);assert.equal(trial.calls.includes('leyline'),false);
    assert.equal(JSON.parse(trial.data['last-run.json']).status,'single_boss_trial_completed');
    const empty=fixture({snapshots:[[2,0,6,2]],rewardKinds:0});await empty.run();
    assert.equal(JSON.parse(empty.data['last-run.json']).status,'boss_pending_no_inventory_gain');
    assert.equal(JSON.parse(empty.data['progress.json']).pendingBoss,null);
    assert.equal(empty.calls.includes('leyline'),false);
    const uncertain=fixture({snapshots:[[2,0,6,2]],rewardKinds:2});await uncertain.run();
    assert.ok(JSON.parse(uncertain.data['progress.json']).pendingBoss);
    const blocked=fixture({progress:JSON.parse(uncertain.data['progress.json'])});
    await assert.rejects(blocked.run(),/尚未核实/);assert.deepEqual(blocked.calls,[]);
    const crash=fixture({bossError:true});await assert.rejects(crash.run(),/boss interrupted/);
    assert.ok(JSON.parse(crash.data['progress.json']).pendingBoss);
    const postFailure=fixture({snapshots:[[4,2,4,2],[4,2,4,2],[]]});await assert.rejects(postFailure.run());
    assert.ok(JSON.parse(postFailure.data['progress.json']).pendingBoss);
    const decrease=fixture({snapshots:[[4,2,4,2],[4,2,4,2],[1,0,1,1],[1,0,1,1]]});
    await assert.rejects(decrease.run(),/总量下降/);
    const bounded=fixture({target:106,snapshots:Array.from({length:14},(_,i)=>[Math.floor(i/2),0,4,2])});
    await assert.rejects(bounded.run(),/调用上限/);assert.equal(bounded.calls.filter(c=>c==='boss').length,6);
    const retry=fixture({inventoryOnlyTrial:true,switchSuccess:false,snapshots:[[2,undefined,6,2]],scanError:'Sequence contains more than one matching element'});
    await retry.run();assert.deepEqual(retry.calls,['scan','scan','scan']);
    assert.deepEqual(JSON.parse(retry.data['last-run.json']).inventory,[2,0,6,2]);
    const twice=fixture({scanError:'Sequence contains more than one matching element',repeatedScanError:true});
    await assert.rejects(twice.run());assert.deepEqual(twice.calls,['scan','scan']);
    const other=fixture({scanError:'another native failure'});
    await assert.rejects(other.run());assert.deepEqual(other.calls,['scan']);
    const flowerFail=fixture({leylineError:true});await assert.rejects(flowerFail.run(),/leyline interrupted/);
    assert.equal(flowerFail.fight.StrategyName,'previous');
    console.log('PASS: equivalent units, zero tiers, crafting, between-run spending, cumulative progress, interrupted reward reconciliation, task gates, one-round trial, native-read retry, bounded loops, leyline transition and restoration.');
})();

