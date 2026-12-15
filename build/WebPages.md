# 功能页面

入口为 `Nikkiward/Web/pages/index.html`。六个常驻目的地是 home、gallery、favorites、journal、wish、settings，另有一个按需出现的 automation。home 返回启动页。其余目的地在 MainPage 的页面登记表查找适配器，功能目的地均使用网页。官方手账浏览器、照片工坊与内嵌的 MaaNikki 界面各有自己的宿主。

## 新增页面

1. 在 `Nikkiward/Features/Pages/<Name>PageBridge.cs` 中实现 MainPage 的 partial 成员，提供一个 PageAdapter。构造参数依次是模块文件夹名、动作白名单、当前状态的快照函数和异步动作处理函数。状态字段用 camelCase。系统文件选择、数据读写、业务校验都在适配器完成。
2. 在 `MainPage.WebPages.cs` 的 Register 调用增加一对路由和适配器，例如 `("gallery", GalleryPageAdapter())`。两个路由可引用同一个模块。顶栏、模块加载器和其他页面均无需修改。
3. 添加 `Nikkiward/Web/pages/<module>/page.css` 和 `page.js`。CSS 选择器限定在模块根元素内。普通脚本用闭包保持私有作用域，通过 `registerPage` 导出生命周期，以兼容直接用浏览器打开 file URL。

```js
(() => {
  let listeners;
  function mount({root, page, send, commands}) {
    listeners = new AbortController();
    const button = document.createElement('button');
    button.textContent = '刷新';
    const refresh = () => send('refresh');
    button.addEventListener('click', refresh, {signal:listeners.signal});
    root.append(button);
    commands.push(['当前页面', '刷新', refresh]);
    return state => { button.disabled = state.busy; };
  }
  function unmount() { listeners.abort(); }
  registerPage('example', {mount, unmount});
})();
```

挂载只发生在进入路由时。返回的函数接收首份及后续状态。切走时 unmount 负责取消页面的订阅、定时器及异步工作，底座随后清空 DOM 和命令。路由、模块、皮肤与明暗由原生发送，底座更新 html 的 data-skin、data-tone。数据变化时原生调用当前宿主的 Refresh。页面用 `send(action, fields)` 发送 `{page, action, …fields}`，原生检查来源、当前页面及该适配器白名单，再交给处理器。顶栏和命令面板直接发送 `{action:'navigate', to:'journal'}`，无需等待页面状态。模块内可使用 `send('navigate', {to:'journal'})`；这类消息带有 `page`，宿主只接受当前就绪页面的请求。可恢复的文件错误显示在当前页面，宿主、模块载入、适配器取状态或序列化失败时，内容区显示失败原因，并提供重试和回首页，原因在启动检查的「功能页面」中查看。

方块容器（卡片、输入框、下拉面板、菜单和表格容器）的 `border-radius` 使用 `var(--r-box)`，上限为 10px。按钮和小标签使用 `var(--r-pill)`，保留皮肤的胶囊圆角。两项变量均由 components.css 定义。

## 按需出现的目的地

`pages.js` 的 `optional` 列出只在外壳点名时才显示标签的目的地，目前只有 automation。原生在每条 state 消息里带 `optional` 数组（`MainPage.OptionalDestinations`），页面据此显示或收起标签；命令面板始终列出全部目的地。标签出现或消失会改变顶栏可点击区域的右边界，`WebPagesView.Refresh` 在数组变化时重新测量标题栏。对照用例不带 `optional` 时这些标签保持收起，原有页面的回归基线不受影响。

## 自动化页面

路由 `automation`，适配器在 `Features/Pages/AutomationPageBridge.cs`，不依赖界面的部分在 `Features/Automation/`。

- 自动化由用户电脑上已有的第三方程序完成：MaaNikki（AGPL-3.0）与奇想盒 Whimbox（GPL-3.0）。仓库不包含它们的代码、资源或安装包，应用不下载、不更新它们。新增能力时保持这条边界：只通过它们公开的启动参数和本机接口交互，不搬运它们的实现。
- 用户接受页面上的须知后才能关联程序，标签也在这之后出现。记录保存在应用数据目录的 `ExternalTools/automation.json`：接受时间、两个程序的路径与 SHA-256、上次选的 MaaNikki 配置。程序文件变化后要用户确认才继续；启动前总会重新计算哈希。这个哈希只是「程序变了」的提示，不是防篡改的封条：程序旁边的脚本和库不在其中。
- 页面发来的动作带着它当时显示的目标（配置名、任务编号），原生在执行前按最新状态核对，对不上就只刷新页面。首次读取状态返回之前页面不画工具卡片，免得先闪一下「尚未关联」。
- MaaNikki：只读它文件夹里的 `interface.json` 和 `config/mxu-MaaNikki.json` 来列出配置。「开始执行」用它自己的 `--autostart --instance=<配置名> [--quit-after-run]`。它没有单实例保护，检测到进程在运行时不再启动第二份。
- MaaNikki 的 Web 界面：运行中的 MaaNikki 在本机回环地址提供 Web 界面（默认端口 12701，被占用时顺延九个）。别的同框架程序用同一个默认端口，对方自报的名字也不可信，所以 `MaaNikkiProbe` 不向端口发任何请求，而是向 Windows 查询这十个端口的监听进程（`LocalProcesses`），只认运行着已关联程序的那个进程：进程文件就是关联的文件，或者同名且内容与确认过的哈希相同；读不到文件路径的进程（权限高于启动器）按进程名认。
- 内嵌界面：`AutomationConsolePage` 用独立的 WebView2 数据目录 `AutomationWebView2`。不开宿主对象和网页消息，权限请求一律拒绝且不记入配置；导航限制在打开时的回环地址，并且每次加载前重新核对监听进程；只有用户点击的站外链接才交给系统浏览器。WebView 在页面离开屏幕后才关闭，提前关会留下一帧黑块。
- 奇想盒：检测到 `whimbox_app` 进程后连接它后端的 `ws://127.0.0.1:8350`（JSON-RPC 2.0），用 `plugin.list` 取工具、`session.list` 取已有会话、`task.run` / `task.stop` 发起和停止，`event.run.*` 通知更新状态与运行记录。只加入已存在的会话，不调用 `session.create`；只跟随所加入会话的任务；需要参数的工具留给奇想盒自己的界面。后端是桌面程序拉起的另一个进程，连接没有像 MaaNikki 那样绑定到监听进程，收到的内容一律按不可信文本显示。
- 对照入口 `?mock=automation`，另有 `automation-notice`、`automation-empty`、`automation-running`、`automation-changed` 和按皮肤命名的 `automation-atelier/stitch/journal/wishstar`。

## 按标识供图

相册通过 `WebPagesView.RegisterImages` 登记供图函数和离页清理回调。页面请求 `https://page-image.nikkiward.invalid/<查询版本>/<照片标识>`。原生只接受当前查询已签发的标识，最多并发读取三张缩略图；未知或失效的标识返回 404。页面的 CSP 在 `img-src` 中允许这个独立主机。

供图主机必须保持未映射状态。实机验证中，WebView2 将映射到 `Web` 文件夹的 `pages.nikkiward.invalid` 请求直接解析为本地文件，未触发 `WebResourceRequested`。把供图路径挂在这个主机下，会让列表正常显示而所有缩略图都找不到文件。

## 对照与发布

在 `Nikkiward/Web.dev/pages/<路由>/cases.js` 读取 mock 和 tone，调用 `receivePage({type:'state',page,module,skin,tone,state})`，与正式页面共用挂载和渲染。普通浏览器打开 `Nikkiward/Web/pages/index.html?mock=wish`。另有 wish-empty、wish-records、wish-atelier、wish-stitch、wish-journal、wish-wishstar，亮色加 `&tone=light`。正式宿主只接受固定入口地址。Web.dev 不进入发布包。

共用部件位于 Web/shared/components.css、commands.js，主题值来自 theme.css。改完运行 `pwsh -File build/Update-WebManifests.ps1`，发布检查按 WebSkins.sha256 验证。路由和数据逻辑在 Nikkiward.ProfileBuilder.Tests 中验证。

## 设置分区

设置页使用同一条 `settings` 路由。左栏来自 `Features/Pages/Settings/SettingsSections.cs`，其中列出稳定的分区 ID、显示名和开发者模式可见性。设置概览位于高级，运行状态可打开启动检查抽屉。

- 在 `Web/pages/settings/sections/<id>.js` 中调用 `registerSettingsSection(id, (ui, values, state) => { … })`。外壳按 ID 加载脚本，提供行、开关、选择器和输入框。路径及用户文本通过 DOM 的文本属性显示。
- 在 `Features/Pages/Settings/` 添加分区的状态投影和字段校验，以及 `<Name>.Native.cs` 中的原生保存和动作处理。返回的 `PageAdapter` 使用相同 ID，声明本分区的动作白名单。选择文件、系统链接、确认框和持久化由原生执行。
- 将适配器工厂加入 `SettingsPageBridge.cs` 的 `adapters`。现有分区只需在这里登记一次，导航便会使用网页。新分类须同时登记分区 ID 和网页适配器。
- 外壳发送 `section` 动作，携带 `section` 和 `op`。单字段变更使用 `change` 并携带 `field` 与字符串 `value`。原生从当前模型取值，校验后保存并回传快照。宿主校验分区可见性和操作白名单。新增分区时在测试宿主覆盖状态、保存和无效输入，并更新网页发布哈希。
- 对照入口为 `?mock=settings`，另有 `settings-general`、`settings-about`、`settings-real` 以及按皮肤命名的 `settings-atelier/stitch/journal/wishstar`（分别使用完整的 `settings-` 前缀）。其他分区使用 `settings-download`、`settings-file-management`、`settings-advanced`、`settings-journal-cache`、`settings-files`、`settings-status`、`settings-components`、`settings-diagnostics`、`settings-contract`；`settings-developer` 展示完整导航。用 `&tone=light` 或 `&tone=dark` 指定明暗。

启用开发者模式后，在设置页命令面板选择「档案与渠道工具」，可查看档案来源、选择安装目录、预演或管理单本体渠道。
