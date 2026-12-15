(() => {
  const params = new URLSearchParams(location.search), name = params.get('mock');
  const kind = name.slice(11);
  const skin = ['atelier','stitch','journal','wishstar'].includes(kind) ? kind : 'cinema';
  const linked = {linked:true,ready:true,changed:false,canLink:true,canConfirm:false,canUnlink:true};
  const maaNikki = {...linked,status:'已关联 · v0.9.52',path:'D:\\Tools\\MaaNikki\\MaaNikki.exe',running:false,activity:'未运行',problem:null,
    instances:[{name:'日常任务',runnable:true,detail:'已勾选 9 / 14 项'},{name:'周常与幻境',runnable:true,detail:'已勾选 4 / 6 项'},
      {name:'小号',runnable:false,detail:'名称重复，MaaNikki 不会执行'},{name:'小号',runnable:false,detail:'名称重复，MaaNikki 不会执行'}],
    instance:'日常任务',quitAfterRun:true,canOpen:true,canRun:true,canConsole:false,canChoose:true};
  const whimbox = {...linked,status:'已关联 · 3.3.3',path:'C:\\Program Files\\whimbox_app\\whimbox_app.exe',connected:true,activity:'已连接，空闲',
    tools:[{id:'nikki.all_in_one',name:'一条龙',description:'一条龙，一键完成所有日常任务'},{id:'nikki.dig',name:'美鸭梨挖掘',description:'美鸭梨挖掘'},
      {id:'nikki.zhaoxi',name:'完成朝夕心愿',description:'完成朝夕心愿'},{id:'nikki.xinghai',name:'完成星海拾光',description:'完成星海拾光'}],
    oneDragon:true,log:[],canOpen:true,canRun:true,canStop:false};
  const unlinked = {status:'尚未关联',linked:false,ready:false,changed:false,path:null,canLink:true,canConfirm:false,canUnlink:false};
  const states = {
    notice:{acknowledged:false,busy:false,message:null,maaNikki:null,whimbox:null},
    empty:{acknowledged:true,busy:false,message:null,maaNikki:{...unlinked},whimbox:{...unlinked,connected:false,log:[]}},
    running:{acknowledged:true,busy:false,message:'已请求 MaaNikki 按所选配置执行。',
      maaNikki:{...maaNikki,running:true,activity:'运行中 · 本机端口 12701',canOpen:false,canRun:false,canConsole:true},
      whimbox:{...whimbox,activity:'正在执行：一条龙',task:'task_1',canRun:false,canStop:true,
        log:['开始执行一条龙任务…','进入游戏主界面','开始：美鸭梨挖掘','挖掘奖励已领取','开始：素材激化幻境','消耗活跃能量 80','开始：朝夕心愿']}},
    changed:{acknowledged:true,busy:false,message:null,
      maaNikki:{...maaNikki,status:'程序文件有变化，等你确认',ready:false,changed:true,canConfirm:true,instances:null,instance:null,activity:null},
      whimbox:{...unlinked,status:'已关联，但程序不在原处',linked:true,path:'C:\\Program Files\\whimbox_app\\whimbox_app.exe',canUnlink:true,connected:false,log:[]}}
  };
  const state = states[kind] ?? {acknowledged:true,busy:false,message:null,maaNikki,
    whimbox:{...whimbox,log:['任务已完成。']}};
  receivePage({type:'state',page:'automation',module:'automation',skin,tone:params.get('tone') === 'light' ? 'light' : 'dark',
    optional:state.acknowledged ? ['automation'] : [],state});
  const controls = document.createElement('div');
  controls.className = 'wc';
  controls.setAttribute('aria-hidden','true');
  controls.innerHTML = ['M0 5.5h10','M.5.5h9v9h-9z','M0 0l10 10M10 0L0 10'].map(d =>
    '<span><svg viewBox="0 0 10 10"><path d="'+d+'"/></svg></span>').join('');
  document.body.append(controls);
})();
