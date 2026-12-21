"""Pinned source lines reviewed against the V2 implementation. Notes describe scope, not pass rates."""
NOTES = """app_release
21|Software|U01 downgrade|旧版及同版不得覆盖当前安装
28 50 56 59|Software||启动缓存、失败重试和并发合并仍需集成
32 46|Software|Q01 visible repository no release|区分无发布与不可用，私有仓库和超时需分别注入
83 94 98 103|Upgrade|U01 traversal|按固定文件清单和摘要校验，机器值扫描需专项复核
106 111|Storage||旧版下载路由改为本机便携包，活动导出保护需对照
cancel_retention
28|ConfigurationReview|B10 discard stale result|检查并发刷新与旧结果失效，需增加恢复任务场景
49 129 165 189|Jobs|B05 no inferred success|进程身份不明时保留占用，需补权限拒绝和查询失败
79 181 198|Jobs|B06 observed exit|终态须结合退出与锁，跟踪句柄优先级需验证
91 136|Jobs||核对重启接回、终止时间和后续任务切换
113|Jobs|B06 protected|恢复动作不允许强制终止
215|Jobs|B07 keep recent 30|保留活动、未知和异常记录，仍需组合样例
chain_profile
27|Topology|direction|仅出口使用前置，空组另有 empty group 用例
46|Topology|nested|拒绝嵌套，需分别复核缺失订阅和节点
54|Client|B08 path containment|订阅文件名必须受限于配置目录
59|Topology|import dns|域名边界与节点解析类型需同时核验
clash_process
43 61 70|WindowsClient||待按原模拟验证旧进程已退出、超时和无客户端三条分支
config_health
14|Compiler||需逐项核对海外排除优先级与相同出口 DNS
32|Health|P02 stale audit|旧报告失效，需补旧配置与地区漂移
57 65 72|Program||WPF 替换网页窗口，不提供外部 URL 和浏览器任务入口
configuration_performance
41|YamlCodec|yaml|复核编码、解析失败与降级语义
54 86|ConfigurationReview|S06 expired preparation|需补一次性预取、原始来源摘要和越界令牌
91|Rules|K01 malformed/truncated|只在来源校验后发布
114|Client|ambiguous|当前枚举远程订阅，仍需验证无关 YAML 解析失败隔离
128|Deployment|drift|提交时核对配置指纹和文件版本
156|Health||首次读取、无缓存和脚本优先顺序需验证
183 193|ConfigurationReview|scope review|作用域推荐和界面清除时机需联合验证
dns_filter
1|Packets|O03 DNS request 65|按隔离规则只核对报文，未运行真实监听器或内核
gist_import
168|PrivateSync|M04 authentication|密码与绑定校验，跨设备完整往返未验证
305|Downloads||超时任务须先返回，需模拟阻塞传输
380|Topology|mode 11|离线导入拓扑生成，缺少各模式连续导出再导入
472|ProfileRegistry|M03 mutation|来源变更失效，需复核原位替换和旧绑定
528|LiveActions||导入页面和私密字段隐藏需补界面验证
gui_background
17|Jobs||核对终止后计时冻结
39 166 172|MainWindow||旧版模拟 DOM 与当前窗口分开检查，结果传递需复核
93 103 178|ConfigurationReview|B10 discard stale result|失效结果拒绝，软失败保留旧值和重读需补测
gui_lifecycle
22 39 53|LiveActions||核对二次窗口在保存时阻止退出及关闭后拒绝新修改
29 47|Program||WPF 主窗口控制退出，不再由浏览器进程推断
61|Broker||设置恢复采用本地子进程，需验证慢任务期间可交互
89|Jobs|B09 partial start discarded|记录发布失败不能冒充新状态
gui_server
45|Drills|O09 wrong id|仅允许有失败凭证的对应演练
57|WindowsAudit|O09 changed configuration|核对快照前后修订与规则变化
75 83 101|Session||单实例由互斥量和同用户管道接回，关闭再打开需复核
110|SnapshotVault|I01 never recapture|首次基线不得因损坏重建
153 517 525 536 543 551 715|Broker|B02 same session handshake|HTTP 会话和跨源检查改由固定消息、进程身份和本地管道约束
158|SnapshotVault|I04 exact confirmation|删除保护和确认，桌面入口待覆盖
183 231|Upgrade|U01 silent mock|本机更新替换网页路由，需验证后台检查与并发下载
201|Storage|P07 single use|维护确认与一次性预览令牌
248|Exports|N04 local export|仅保留受限的本地目标
367 396 418|Remote|N05 public|仅允许指定私有目标，打开网页行为未验证
566 594|Operations|deployment Normal|首次应用与重配分别需要不同前置条件
621 651 694|Records|P03 job console|核对终态、授权控制台和错误日志分类
683|LiveActions||需复核主窗口关闭时的任务生命周期
732|Schedule|L01 accepted integer|天数由表单验证后进入设置事务
742 764|Jobs|B06 protected|终止前检查归属和写操作边界
794|Health||标记扫描性能与完整校验分开核对
gui_settings
37|Schedule|L02 manual removal|定时和手动切换及移除
59|Schedule|L03 rollback|写入失败回滚设置文件和注册
job_boundaries
37 44 83|Broker||需要进程启动、句柄等待和最终日志故障注入
local_maintenance
94|Storage|P07 protected job|仅清理终态且过期的任务
maintenance
32|Program||自包含程序不再依赖 Python 优化标志
39|WindowsClient|deployment NewProcess|替代进程阻断，需验证原路径重启
68 91|Operations|B03 unresolved rule transaction|事务互斥和令牌路径边界
109 114|Guard|G08 stale owner|原始快照及过期看护单次恢复
144|Records|P04 no raw data|错误输出只含允许字段
202 237|SystemMerge|F09 Docker later login preserved|保留后续用户修改，损坏文件需再验证
227 232|Rules||需比较原始 LAN 列表和规范化差异
242|LiveActions|safe errors|错误输出不含订阅内容
managed_chain
56 82|Topology|mode 5|独立静态不要求订阅，需多轮共存检查
141|Topology|invalid endpoint|静态地址和协议校验
152 192 242|Compiler|mode 4|同一生成器覆盖多种拓扑，需逐字段比较
166|SnapshotVault|I01 never recapture|重复应用保留首次基线
178|Topology|loop|拒绝相同跳点，不替换缺失节点
257 280|Topology|limiting quota|流量采用剩余最少及最早到期，需核实账户写回
302 318 418|RuleFiles|K10 raw index rollback|索引、注册与流量更新回滚
342|ClientMerge|I05 retained later subscription|恢复保留后续订阅
353 362 370|Topology|direction|方向验证，需注入重新加载后前置丢失
406 471 479|RuleFiles|K08 companions|活动和伴随拓扑联动，需重复切换
429 443|SelectionForm||表单分离敏感字段，仍需端到端验证状态记录脱敏
500|Mobile|mode 5|独立静态的移动导出和恢复需联测
522 533|Client||保留名、保留网段和删除后名称复用需补测
network_health
51|Health|P02 same count wrong policy and duplicate node|完整内容和来源一致性
node_region
14 22|Models|regions|国旗、国家名、未知和歧义分开处理
pending_settings_guard
23 67|RestoreTransaction|B03 malformed or pending settings|未决和损坏阻断，终态及无标记允许
30 51 58 82 91|Operations|B03 unresolved rule transaction|普通入口和重配的阻断时机需逐一核验
75|Guard|B03 pending firewall blocks restore|恢复通道不得跳过防火墙保护
preview_config
5|ClientMerge|I11 missing pinned group|只接受固定组中的原节点
10 19|ConfigurationReview|D01 proxy value hidden|只显示存在性，DNS 与 URL 脱敏需补测
16|Health|P02 incomplete observations|缺失与关闭须区分
region_profile
23 30|Models|fallback|未知地区处理与地区字段完整性需分开核对
37|LiveActions||独立 JSON 命令改为统一程序入口
routing
24 104|Networks|E04 selected cache frozen|使用选中订阅的局域网规则并冻结
28 33 36 39 43 47 52|Networks||需要补齐私有后缀、反向区和范围边界的同输入对照
55 114|Networks|missing cache|缺失缓存拒绝，另需检查不安全内容
59 70 75|Compiler|listener|附加监听器和入口限制需正反例
83 87|Compiler||验证直连、全局、进程模式的运行时拒绝
rule_download
7 26|Rules|K01 malformed/truncated|来源完整性，需补并发计数和失败前后文件状态
46 56|Downloads|M01 size|区分规则与导入的大小上限，需核对重试次数
run_prompts
48 64|Operations|B03 malformed or pending settings|控制台走相同事务互斥
58 115 118 132|SelectionForm|exact selection|节点全名和订阅绑定，不做自动替代
74 109 146|Jobs|B05 persisted|进度、失败耗时和本地日志需对照
89|Topology|mode 5|无订阅静态预检
101|WindowsHost||下载在关停前执行，需模拟超时与失败
124 128 139|LiveActions||当前按完整名称和编号录入，需补交互重试
153|Program||自包含替代启动时 Python 检查
161 172 203|Broker||取消授权、输出捕获和退出码仍需故障注入
231|Deployment|deployment FirewallFailure|防火墙失败回滚和报告
runtime_provenance
16 26 34 41 49 58 78|Upgrade|U01 traversal|自包含发行改为签名、文件白名单与摘要，旧运行时来源校验已替换
safe_reconfigure
12 25|WindowsHost||仅国内恢复目标，不访问被禁止的服务，需覆盖降级路径
42|SnapshotVault|I09 plan precedence|禁止替换原始指针
56|Broker||固定参数，不提供浏览器启动路径
70 75|Guard|I07 separate watcher survives owner exit|看护归属与退出恢复
94 99 104|Reconfigure|G05 deadline 180|阶段超时需验证阻塞管道与未退出工作进程
109|WindowsRestore|I10 never replay old YAML|使用当前配置重新加载
114|Guard|I08 PID reuse emergency fallback|进程编号与启动时间同时核对
safety_audit
30 47 50|Drills|O07 restore after leak|故障前后检查防泄漏和强制恢复
57 77 234|Drills|O01 RecoveryFailed|保留失败标记以便核对重试
85 290|Drills|O01 NoTcpControl|缺少正向对照或未就绪不得注入故障
95 100 112|Audit|O01 FirewallDenied|防火墙初检与末检需分开验证
116|Audit|O02 finally TunDnsLeak|故障后仍执行最终检查
120 159 175 180|Audit|O10 incomplete or mixed|各阶段证据、修订与旧报告降级
190 222 257|Drills|O09 separate watcher recovered after worker exit|准备及演练窗口、自动恢复和手动重试
297|Controller||控制管道截止时间和取消需补边界
settings_transactions
57 69|Schedule|L03 original XML DACL and disabled state|恢复原任务及文件，缺失任务独立测试
84 91|Schedule|L04 operation lock|跨进程互斥与并发保存
144 154|Journal|K10 corrupt backup|设置事务还需相同篡改样例
snapshot_store
51|SnapshotVault|I01 legacy single folder|旧版未固定基线保护
75 95|SnapshotVault||递归链接拒绝及删除前保持所有文件
snapshots
28 60 118 134|SnapshotVault|I06 no concurrent restore|锁定文件、进程退出和跨进程互斥
87 94|Controller|I11 settle and one startup retry|启动重试与重载失败
146|Deployment|deployment GuardFailure|前置检查失败不能关停客户端
subscription_restore
76 86 92 105 112 204|ClientMerge|I11 user script survives|后续订阅与脚本归属需逐轮比较
144|Controller|I11 require route validation|运行时来源与路由一致性
218|Controller|reload no content|204 完成与超时处理
update_failure
7 14|Records|safe errors|中文错误原因和本地详情隔离
update_task
31|Schedule|L02 matching|状态读取不得改变任务
updates
12 18 23|Rules|K02 normalized|域名、地址段和来源失败处理
66|Sync|N06 paused|需确认绑定授权与非活动配置跳过
144 158 168 440 453|RuleFiles|K11 entry changed|重读订阅、来源及伴随脚本，禁止替换缺失节点
204|Journal|K10 local recovery|无配置恢复不应下载
223 228 260 289|Rules|K04 threshold|迁移阈值、BGP 例外及 LAN 变化需联合验证
293 297 302 311 329 337|RuleFiles|K09 file readback failed|逐步核对发布失败后的文件与运行时补偿
378|LiveActions||需增加跳过原因和安全计数展示
414 445 460|RuleFiles|K08 companions|活动与非活动拓扑分别更新
verification
33|Audit|B03 exclusive lock|真实探测前检查互斥，未运行真实探测
41|Deployment|I07 no audit on reconfigure|区分配置内部和提交后的验收
80|Drills|O01 Static|独立静态故障范围
122 130 162 174 382|Audit|O01 RecoveryFailed|恢复重试、错误地区和失败证据
137 145|Connectivity||需要补初始重试和并发时序
185 194 269 280 285 369 372 376|Audit|O10 incomplete or mixed|故障与恢复证据隔离，需验证阶段汇总
203 212 216 220 228 233|WindowsProbes|O01 ToolFailure|失败与超时处理，进程树清理和非交互待复核
291|Records|P03 folder restrictions|拒绝越界标识
294 300|Drills|O02 finally FrontLeak|检查运行模式与故障后恢复
305 323 335 336 405 435|Connectivity|O05 pinned lookup|UDP 路由、映射和套接字生命周期
415|Packets|O11 frozen wrong cookie|复现错误报文标记
416|Packets|O11 frozen wrong sender|复现错误发送方
417|Packets|O11 frozen no mapping|空映射应拒绝
418|Packets|O11 frozen truncated message|截断报文应拒绝
420|Packets|O11 frozen private address|私有映射应拒绝
424|Connectivity|O01 TimeoutFallback|备用端点和原始失败证据
webrtc_bundle
17 27 39 46|BrowserPolicy|bundle|离线资源完整性及模拟运行，未启动浏览器
webrtc_system
35 42 53 65 70 77 84|BrowserPolicy|policy compensation|全局策略范围和恢复，需分别验证浏览器差异
105 122 137 146 203 212 232 238|BrowserPolicy|slot failure|安装槽位、原始记录和旧版迁移需补专项
154 190 195 248 261 273 287|BrowserPolicy|registration and manifest|配置、安装、运行效果分开判定，运行效果未验证
314|BrowserPolicy||独立脚本入口改为统一应用，完整离线往返待核对"""
