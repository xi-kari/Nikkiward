(() => {
  let view, timer;
  function node(tag, text, cls) {
    const el = document.createElement(tag);
    if (text != null) el.textContent = text;
    if (cls) el.className = cls;
    return el;
  }
  // Long folders are cut from the left so the program's own folder and file name stay readable.
  function shortPath(path) {
    const parts = path.split('\\');
    return parts.length > 3 ? '…\\' + parts.slice(-2).join('\\') : path;
  }
  function mount({root, send, commands}) {
    const section = node('section');
    section.id = 'automation';
    section.innerHTML = '<header class="ph"><h1>自动化</h1><div class="meta">由你电脑上的第三方工具完成 · 默认不启用</div><div class="sp"></div></header><p class="note" role="status" hidden></p><div class="body"></div>';
    root.append(section);
    const head = section.querySelector('.ph'), note = section.querySelector('.note'), body = section.querySelector('.body');
    let drawn, chosenTool, wanted;
    function button(label, action, fields, enabled = true, cls = 'btn') {
      const b = node('button', label, cls);
      b.dataset.focus = action + (fields?.tool ?? '');
      b.disabled = !enabled;
      b.onclick = () => send(action, fields);
      return b;
    }
    function fact(label, value, title) {
      const row = node('div', null, 'kv');
      const text = node('span', value, 'v');
      if (title) text.title = title;
      row.append(node('span', label), text);
      return row;
    }
    function actions(...buttons) {
      const box = node('div', null, 'actions');
      box.append(...buttons.filter(Boolean));
      return box;
    }
    function card(title, tool, intro, state) {
      const box = node('section', null, 'mod'), heading = node('h2', title);
      heading.append(node('span', state.status));
      box.append(heading, node('p', intro, 'hint'));
      if (!state.linked) {
        box.append(actions(
          button('关联 ' + (tool === 'maanikki' ? 'MaaNikki.exe' : 'whimbox_app.exe'), 'link', {tool}, state.canLink, 'btn solid'),
          button('去官网下载', 'get', {tool})));
        return box;
      }
      box.append(fact('程序', shortPath(state.path), state.path));
      if (!state.ready) {
        box.append(node('p', state.changed
          ? '程序文件和关联时不一样了，通常是它自己更新过。确认这是你更新的版本后再继续。'
          : '原来的位置找不到这个程序。它可能被移动或删除了。', 'warn'));
        box.append(actions(
          state.changed && button('确认新版本', 'confirm', {tool}, state.canConfirm, 'btn solid'),
          button('重新选择程序', 'link', {tool}, state.canLink),
          button('解除关联', 'unlink', {tool}, state.canUnlink, 'btn ghost')));
      }
      return box;
    }
    function maaNikki(state) {
      const box = card('MaaNikki', 'maanikki',
        '日常、幻境和收集的自动化。任务、选项和按键都在 MaaNikki 自己的界面里设置；这里负责让它执行，并把它的界面显示在启动器里。', state);
      if (!state.ready) return box;
      box.append(fact('状态', state.activity));
      if (state.problem) box.append(node('p', state.problem, 'warn'));
      if (state.instances?.length) {
        const row = node('label', null, 'kv'), select = node('select');
        select.dataset.focus = 'instance';
        for (const item of state.instances) {
          const option = new Option(item.name + '　' + item.detail, item.name);
          option.disabled = !item.runnable;
          select.add(option);
        }
        select.value = state.instance ?? '';
        select.disabled = !state.canChoose;
        select.onchange = () => send('select', {value: select.value});
        row.append(node('span', '执行哪套配置'), select);
        box.append(row);
        const quit = node('div', null, 'kv'), toggle = node('button', null, 'tg');
        toggle.setAttribute('role', 'switch');
        toggle.setAttribute('aria-checked', String(state.quitAfterRun));
        toggle.setAttribute('aria-label', '执行完后退出 MaaNikki');
        toggle.dataset.focus = 'quit';
        toggle.disabled = !state.canChoose;
        toggle.onclick = () => send('quit', {value: String(!state.quitAfterRun)});
        quit.append(node('span', '执行完后退出 MaaNikki'), toggle);
        box.append(quit);
      }
      box.append(actions(
        button('开始执行', 'run', {value: state.instance}, state.canRun, 'btn solid'),
        state.running ? button('在这里显示它的界面', 'console', null, state.canConsole)
          : button('打开 MaaNikki', 'open', {tool: 'maanikki'}, state.canOpen),
        button('解除关联', 'unlink', {tool: 'maanikki'}, state.canUnlink, 'btn ghost')));
      box.append(node('p', state.running
        ? 'MaaNikki 已经在运行，请在它的界面里开始或停止任务。'
        : '「开始执行」用 MaaNikki 自己的启动参数，让它按所选配置里勾选的任务跑一遍。它启动时会请求管理员权限。', 'hint'));
      return box;
    }
    function whimbox(state) {
      const box = card('奇想盒', 'whimbox',
        '奇想盒（Whimbox）的一条龙、日常和跑图。这里通过它在本机开放的接口发起和停止任务，并显示它的运行记录；任务细节在奇想盒里设置。', state);
      if (!state.ready) return box;
      box.append(fact('状态', state.activity));
      const tools = state.tools ?? [];
      const others = tools.filter(tool => tool.id !== 'nikki.all_in_one');
      const row = actions(
        state.canStop ? button('停止', 'whimbox-stop', {id: state.task}, true, 'btn solid')
          : button('一条龙', 'whimbox-run', {id: 'nikki.all_in_one'}, state.canRun && state.oneDragon, 'btn solid'),
        button('打开奇想盒', 'open', {tool: 'whimbox'}, state.canOpen),
        button('解除关联', 'unlink', {tool: 'whimbox'}, state.canUnlink, 'btn ghost'));
      box.append(row);
      if (others.length) {
        const single = node('div', null, 'kv'), select = node('select'), run = node('button', '运行', 'btn');
        select.dataset.focus = 'tool';
        select.setAttribute('aria-label', '单项功能');
        for (const tool of others) {
          const option = new Option(tool.name, tool.id);
          option.title = tool.description;
          select.add(option);
        }
        if (others.some(tool => tool.id === chosenTool)) select.value = chosenTool;
        select.onchange = () => { chosenTool = select.value; };
        run.dataset.focus = 'tool-run';
        run.disabled = !state.canRun;
        run.onclick = () => send('whimbox-run', {id: select.value});
        const group = node('span', null, 'pick');
        group.append(select, run);
        single.append(node('span', '单项功能'), group);
        box.append(single);
      }
      if (!state.connected)
        box.append(node('p', '奇想盒打开并准备好之后，这里会自动连上。它启动时会请求管理员权限。', 'hint'));
      const log = node('ol', null, 'log m');
      log.setAttribute('aria-label', '奇想盒运行记录');
      box.append(log);
      return box;
    }
    // Run records arrive far more often than anything else changes, so they are written in place
    // and the cards around them, with any open list or focused button, stay as they are.
    function writeLog(lines) {
      const log = body.querySelector('.log');
      if (!log) return;
      const pinned = log.scrollTop + log.clientHeight >= log.scrollHeight - 4;
      log.replaceChildren(...lines.map(line => node('li', line)));
      log.hidden = !lines.length;
      if (pinned) log.scrollTop = log.scrollHeight;
    }
    function notice() {
      const box = node('section', null, 'mod notice');
      box.append(node('h2', '启用之前，请先了解'));
      const list = node('ul');
      for (const line of [
        'Nikkiward 自己不操作游戏。这一页只记住你指给它的 MaaNikki 或奇想盒，帮你打开它们、发起一次执行，并显示它们的状态。',
        '这两个工具靠截图识别画面、模拟键盘和鼠标来操作游戏，运行时需要管理员权限。',
        '使用自动化工具可能违反游戏的用户协议，由此产生的后果由使用者自己承担。',
        '它们是各自作者的开源软件，不随 Nikkiward 分发，Nikkiward 也不下载或更新它们。',
        'Nikkiward 只连接这些工具在本机开放的接口，自己不向任何服务器发送数据。在这里显示的 MaaNikki 界面是它自己的网页；工具的联网、更新和统计，以它们各自的说明为准。'
      ]) list.append(node('li', line));
      box.append(list, actions(button('我已了解，启用自动化', 'acknowledge', null, true, 'btn solid')));
      return box;
    }
    function draw(state) {
      // A control is rebuilt disabled while its own action runs, and cannot hold the focus then. It gets
      // the focus back once it can take it, unless the user has gone somewhere else meanwhile.
      const active = document.activeElement;
      if (section.contains(active)) wanted = active.dataset.focus ?? null;
      else if (active && active !== document.body) wanted = null;
      head.querySelector('.btn')?.remove();
      if (state.acknowledged) head.append(button('停用自动化', 'reset', null, !state.busy, 'btn ghost'));
      note.textContent = state.message ?? '';
      note.hidden = !state.message;
      body.className = state.acknowledged ? 'body cols' : 'body';
      // While the linked programs are being looked at for the first time the cards stay away,
      // so nothing is shown as "not linked" for a moment and then replaced.
      body.replaceChildren(...(state.loading ? [] : state.acknowledged ? [maaNikki(state.maaNikki), whimbox(state.whimbox)] : [notice()]));
      section.setAttribute('aria-busy', String(Boolean(state.busy || state.loading)));
      const target = wanted && section.querySelector('[data-focus="' + CSS.escape(wanted) + '"]');
      if (target && !target.disabled) {
        target.focus({preventScroll: true});
        wanted = null;
      }
    }
    commands.push(['自动化', '重新读取工具状态', () => send('poll')]);
    timer = setInterval(() => send('poll'), 3000);
    send('poll');
    view = section;
    return state => {
      const lines = state.whimbox?.log ?? [];
      const shape = JSON.stringify({...state, whimbox: state.whimbox && {...state.whimbox, log: null}});
      if (shape !== drawn) {
        drawn = shape;
        draw(state);
        const log = body.querySelector('.log');
        if (log) { writeLog(lines); log.scrollTop = log.scrollHeight; }
      } else writeLog(lines);
    };
  }
  registerPage('automation', {mount, unmount() { clearInterval(timer); view?.remove(); view = null; }});
})();
