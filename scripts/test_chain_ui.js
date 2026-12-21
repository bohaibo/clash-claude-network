// Offline interaction contract: no browser, network, or system mutations.
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');
const source=fs.readFileSync('gui/js/pages/overview.js','utf8').replace(/^import .*;\r?\n/gm,'').replace(/export /g,'');
const warnings=[];
const context=vm.createContext({AbortController,TextEncoder,ui:{toast:message=>warnings.push(message),el:()=>({})},icon(){},console});
vm.runInContext(source+'\nglobalThis.probe={form,beginApply,applyRegionHint,chainReady,switchMode,loadChoices,testHost:()=>{choicesHost={replaceChildren(){}};renderChoices=()=>{};},resetDrafts:()=>{modeDrafts.single=null;modeDrafts.chain=null;},setData:d=>nodesState.data=d};',context);
const p=context.probe,jobs=[],confirmations=[];
const saved={name:'Saved chain',front_subscription:'front',front_node:'Entry HK',exit_subscription:'exit',exit_node:'Exit SG'};
p.setData({subscriptions:[{uid:'front',nodes:['Entry HK'],front_groups:['Automatic']},{uid:'exit',nodes:['Exit SG']},
 {uid:'saved',nodes:['Saved chain'],chain:saved}],chain_defaults:saved,
 regions:{exit:{'Exit SG':{code:'SG'}},front:{'Entry HK':{code:'HK'}}}});
Object.assign(p.form,{mode:'chain',node:'Exit SG',subscription:'exit',frontNode:'Entry HK',frontSubscription:'front',chainName:'My chain'});
const ctx={state:{configured:true,capabilities:{managed_chain:true}},confirm:async v=>{confirmations.push(v);return true;},startJob:v=>jobs.push(v)};
(async()=>{
 p.applyRegionHint(ctx,p.form.node);assert.equal(p.form.region,'SG');assert(p.chainReady());
 await p.beginApply(ctx);assert.equal(jobs[0].node,'Exit SG');assert.equal(jobs[0].region,'SG');
 assert.equal(jobs[0].chain.name,'My chain');assert.equal(jobs[0].chain.front_node,'Entry HK');
 assert(confirmations[0].subtitle.includes('Entry HK → Exit SG'));
 assert.equal(confirmations[0].preview.rows.find(r=>r.label==='国外连接节点').desired,'My chain');
 Object.assign(p.form,{frontNode:'Automatic',frontGroup:true});
 assert(p.chainReady());
 await p.beginApply(ctx);
 assert.equal(jobs.pop().chain.front_group,true);
 assert(confirmations.pop().subtitle.includes('Automatic → Exit SG'));
 p.form.frontGroup=false;
 assert(!p.chainReady());
 p.form.frontNode='Missing';await p.beginApply(ctx);assert.equal(jobs.length,1);
 p.form.mode='single';await p.beginApply(ctx);assert.equal(jobs.length,2);assert(!('chain' in jobs[1]));
 p.resetDrafts();Object.assign(p.form,{mode:'single',node:'Entry HK',subscription:'front',region:'HK',regionManual:true,search:'my filter'});
 p.switchMode(ctx,'chain');assert.equal(p.form.node,'Exit SG');assert.equal(p.form.region,'SG');assert.equal(p.form.chainName,'Saved chain');

 p.form.chainName='Another chain';p.form.region='US';p.form.regionManual=true;
 p.switchMode(ctx,'single');assert.equal(p.form.node,'Entry HK');assert.equal(p.form.subscription,'front');
 assert.equal(p.form.region,'HK');assert.equal(p.form.search,'my filter');
 await p.beginApply(ctx);assert(!('chain' in jobs.at(-1)));assert.equal(jobs.at(-1).node,'Entry HK');
 p.switchMode(ctx,'chain');assert.equal(p.form.chainName,'Another chain');assert.equal(p.form.region,'US');assert.equal(p.form.frontNode,'Entry HK');
 assert.equal(p.form.node,'Exit SG');
 ctx.state.capabilities.managed_chain=false;const count=jobs.length;
 await p.beginApply(ctx);assert.equal(jobs.length,count);assert(warnings.some(w=>w.includes('重新打开')));
 p.testHost();Object.assign(p.form,{mode:'single',subscription:'',node:''});
 ctx.loadNodes=async()=>({subscriptions:[{uid:'exit',nodes:['Exit SG']},{uid:'saved',nodes:['Saved chain'],chain:saved}],plan_subscription:'saved',plan_node:'Saved chain',active_uid:'saved'});
 await p.loadChoices(ctx);assert.equal(p.form.subscription,'exit');assert.equal(p.form.node,'');
 p.form.node='Exit SG';await p.loadChoices(ctx);assert.equal(p.form.node,'Exit SG');
 p.resetDrafts();
 Object.assign(p.form,{mode:'single',node:'Same name',subscription:'original',region:'HK',regionAuto:{code:'HK'},regionManual:false});
 p.switchMode(ctx,'chain');
 ctx.loadNodes=async()=>({subscriptions:[{uid:'replacement',nodes:['Same name']}]});
 await p.loadChoices(ctx);
 p.switchMode(ctx,'single');
 assert.equal(p.form.node,'');
 assert.equal(p.form.region,'');
 p.setData({regions:{replacement:{'Same name':{code:'US'}}}});
 p.form.subscription='replacement';
 p.applyRegionHint(ctx,'Same name');assert.equal(p.form.region,'US');
 p.applyRegionHint(ctx,'Unknown');assert.equal(p.form.region,'');
 p.form.region='HK';p.form.regionManual=true;
 p.applyRegionHint(ctx,'Unknown');assert.equal(p.form.region,'HK');
 const staticExit={name:'Saved static',front_subscription:'front',front_node:'Entry HK',
   static_exit:{protocol:'socks5',ip:'93.184.215.1',port:1080}};
 p.setData({subscriptions:[{uid:'front',nodes:['Entry HK']},{uid:'static',nodes:[staticExit.name],chain:staticExit}]});
 ctx.state.capabilities.static_exit=true;
 p.switchMode(ctx,'static');
 Object.assign(p.form,{frontSubscription:'front',frontNode:'Entry HK',chainName:'Manual static',region:'US',
   staticProtocol:'socks5',staticIp:'93.184.215.1',staticPort:'1080',staticUser:'test',staticPassword:''});
 assert(!p.chainReady());
 p.form.staticPassword='test-secret';
 assert(p.chainReady());
 for (const ip of ['0.0.0.0','10.1.2.3','100.64.0.1','100.127.255.255','127.0.0.1','169.254.1.2',
   '172.31.1.1','192.0.0.11','192.0.2.1','192.168.1.1','198.19.0.1','198.51.100.1',
   '203.0.113.1','224.0.0.1','255.255.255.255','001.2.3.4','256.0.0.1']) {
   p.form.staticIp=ip;
   assert(!p.chainReady(),ip);
 }
 for (const ip of ['100.63.255.255','100.128.0.0','172.32.0.1','192.0.0.9','192.0.0.10','93.184.215.1']) {
   p.form.staticIp=ip;
   assert(p.chainReady(),ip);
 }
 p.form.staticUser='a:b';
 assert(p.chainReady());
 p.form.staticProtocol='https';
 assert(!p.chainReady());
 p.form.staticUser='测'.repeat(85);
 assert(p.chainReady());
 p.form.staticUser+='x';
 assert(!p.chainReady());
 p.form.staticUser='test';
 for (const invalid of ['a\n','\x7f','\ud800','x'.repeat(256)]) {
   p.form.staticPassword=invalid;
   assert(!p.chainReady());
 }
 p.form.staticPassword='test-secret';
 await p.beginApply(ctx);
 assert.equal(jobs.at(-1).node,'Entry HK');
 assert.equal(jobs.at(-1).subscription,'front');
 assert.equal(jobs.at(-1).chain.static_exit.port,1080);
 assert(!confirmations.at(-1).subtitle.includes('test-secret'));
 Object.assign(p.form,{chainName:staticExit.name,staticSaved:'static'});
 await p.beginApply(ctx);
 assert.equal(jobs.at(-1).node,staticExit.name);
 assert.equal(jobs.at(-1).subscription,'static');
 assert(!('chain' in jobs.at(-1)));
 const singleStatic={name:'Saved direct',direct:true,static_exit:staticExit.static_exit};
 p.setData({subscriptions:[{uid:'direct',nodes:[singleStatic.name],chain:singleStatic}]});
 ctx.state.capabilities.static_direct=true;
 p.switchMode(ctx,'staticDirect');
 Object.assign(p.form,{chainName:'Manual direct',region:'SG',staticIp:'93.184.215.1',staticPort:'1080'});
 assert(p.chainReady());
 await p.beginApply(ctx);
 assert.equal(jobs.at(-1).node,'Manual direct');
 assert.equal(jobs.at(-1).subscription,'');
 assert.equal(jobs.at(-1).chain.direct,true);
 assert(!('front_node' in jobs.at(-1).chain));
 assert(confirmations.at(-1).subtitle.includes('电脑 → 93.184.215.1 → 目标网站'));
 Object.assign(p.form,{chainName:singleStatic.name,staticSaved:'direct'});
 await p.beginApply(ctx);
 assert.equal(jobs.at(-1).subscription,'direct');
 assert(!('chain' in jobs.at(-1)));

 // Secret Gist import mode contract checks
 const savedGist={name:'Saved Gist',gist_import:true,topology:'chain',front_node:'Entry HK',gist_hint:'octo/…123456',has_saved_gist:true};
 p.setData({subscriptions:[{uid:'ManagedChain111111111111',nodes:[savedGist.name],chain:savedGist}],regions:{}});
 ctx.state.capabilities.gist_import=true;
 const previewCalls=[];
 ctx.api={post:async(url,body)=>{
   previewCalls.push({url,body});
   return {
     token:'a'.repeat(32),
     replace_uid:body.saved_uid || '',
     summary:{
       default_name:'Gist SG Node',
       ...(body.private_password || body.use_saved_private ? {private_groups:{added:2,updated:0,enabled:1,switches:true,names:['A','B']}} : {}),
       topology:'chain',
       topology_label:'链式代理配置',
       front_label:'Chain-Front-Pinned',
       front_count:1,
       front_group:false,
       exit_label:'Gist SG Node',
       udp_blocked:false,
       region_hint:{code:'SG',source:'gist'},
       gist_hint:'octo/…999999',
     },
   };
 }};
 vm.runInContext('Object.assign(globalThis.probe,{fetchGistPreview,gistImportReady});',context);
 p.switchMode(ctx,'gistImport');
 assert(!p.gistImportReady());
 p.form.gistUrl='https://gist.github.com/octo/'+'a'.repeat(32);
 await p.fetchGistPreview(ctx,{privateOptions:{private_password:'offline test password',restore_switches:true}});
 assert(!JSON.stringify(p.form).includes('offline test password'));
 assert.equal(previewCalls.length,1);
 let finish;
 const delayed = p.fetchGistPreview({...ctx,api:{post:()=>new Promise(resolve=>{finish=resolve;})}});
 p.switchMode(ctx,'single');
 finish({token:'stale',summary:{}});
 await delayed;
 p.switchMode(ctx,'gistImport');
 assert.equal(p.form.gistLoading,false);
 assert.equal(previewCalls[0].url,'/api/gist-import/preview');
 assert.equal(previewCalls[0].body.restore_switches,true);
 assert.equal(p.form.gistSummary.private_groups.added,2);
 assert.equal(p.form.gistToken,'a'.repeat(32));
 assert.equal(p.form.chainName,'Gist SG Node');
 assert.equal(p.form.region,'SG');
 assert.equal(p.form.gistRegionSource,'gist');
 assert(p.gistImportReady());
 p.switchMode(ctx,'single');
 p.switchMode(ctx,'gistImport');
 assert.equal(p.form.gistToken,'a'.repeat(32));
 assert.equal(p.form.chainName,'Gist SG Node');

 await p.beginApply(ctx);
 const importJob=jobs.at(-1);
 assert.equal(importJob.node,'Gist SG Node');
 assert.equal(importJob.subscription,'');
 assert.equal(importJob.region,'SG');
 assert.deepEqual(JSON.parse(JSON.stringify(importJob.gist_import)),{token:'a'.repeat(32),name:'Gist SG Node'});
 assert(!JSON.stringify(importJob).includes('gist.github.com'));
 Object.assign(p.form,{gistSaved:'ManagedChain111111111111',gistToken:'',gistSummary:null,gistReplaceUid:'',chainName:'Saved Gist',region:'JP'});
 assert(p.gistImportReady());
 await p.beginApply(ctx);
 const reapplyJob=jobs.at(-1);
 assert.equal(reapplyJob.node,'Saved Gist');
 assert.equal(reapplyJob.subscription,'ManagedChain111111111111');
 assert(!('gist_import' in reapplyJob));
 await p.fetchGistPreview(ctx,{savedUid:'ManagedChain111111111111'});
 assert.equal(previewCalls.at(-1).body.saved_uid,'ManagedChain111111111111');
 assert.equal(p.form.gistReplaceUid,'ManagedChain111111111111');
 assert.equal(p.form.chainName,'Saved Gist');

 await p.beginApply(ctx);
 const refetchJob=jobs.at(-1);
 assert.equal(refetchJob.subscription,'ManagedChain111111111111');
 assert.deepEqual(JSON.parse(JSON.stringify(refetchJob.gist_import)),{token:'a'.repeat(32),name:'Saved Gist',replace_uid:'ManagedChain111111111111'});
 const previousJobs=jobs.length;

 await p.fetchGistPreview(ctx,{savedUid:'ManagedChain111111111111',privateOptions:{use_saved_private:true},review:true});
 assert.equal(jobs.length,previousJobs+1);
 assert(!JSON.stringify(jobs.at(-1)).includes('private_password'));
 ctx.state.capabilities.gist_import=false;
 const beforeCount=jobs.length;
 await p.beginApply(ctx);
 assert.equal(jobs.length,beforeCount);
 for(const confirmation of confirmations){
   assert.equal(confirmation.title,'配置变更预览');
   assert(confirmation.requireCheck);
   assert(!JSON.stringify(confirmation).includes('test-secret'));
   assert(!JSON.stringify(confirmation).includes('gist.github.com'));
 }
 console.log('Offline chain UI checks passed');
})().catch(e=>{console.error(e);process.exitCode=1;});
