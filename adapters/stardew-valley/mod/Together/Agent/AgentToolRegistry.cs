using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.TerrainFeatures;

namespace Together;
public sealed class AgentToolRegistry {
    private readonly ModEntry mod;
    private readonly PlayerExecutor player;
    private readonly NativeMenuTools menus=new();
    public AgentToolRegistry(ModEntry mod,PlayerExecutor player){this.mod=mod;this.player=player;menus.ProfessionSelected=mod.RememberProfession;menus.ValidateRecipe=player.ValidateRecipe;menus.StartBusinessAction=player.Start;menus.Evidence=mod.RecordMenuEvidence;menus.Stop=mod.StopMenuNoEffect;}
    public void Reset()=>menus.Reset();
    public static bool IsPlayerMutation(string name)=>name.StartsWith("player.") || name=="festival.desert_challenge" || name.StartsWith("menu.") && name!="menu.read";
    public static readonly Dictionary<string,string> Catalog=new(){
        ["context.read"]="{sections?:[string],section?:assets|labor_budget|planting_execution|farm_cleanup|service_hours|inventory_plan|companions|progression|business|day|schedule|earlier_observation_summaries|recent|memory|goals|operating_candidates|decision_review|sleep_review|plan|task_card|prerequisites}: 读取会影响下一步的字段；section或sections(1..4)二选一，结果可用query.read续读。",
        ["tools.lookup"]="{names?:[string],query?:string,group?:farm|layout|trade|storage_production|progress_social|animals|exploration|menu,work_profiles?:[farm|resource|storage|fish|mine|animals|production]}: 加载所选工具/工作能力，names最多12，query最多100字；下轮可调用，保留三轮，活动任务持续保留。无参数返回索引。",
        ["beach.read"]="{}: 海滩桥梁和老水手实际状态。",
        ["player.beach"]="{mode:bridge|pendant,budget?:int,keep_gold?:int}: 自动走到海滩修桥或购买美人鱼吊坠，原生消耗300木材或5000金；等待原生动画，核验结果。",
        ["family.read"]="{}: 读取原生婚姻、孩子、预产期及持久家庭策略；未配置生育策略时不替模型决定。",
        ["strategy.family"]="{partner?:原生婚恋人物名,accept_children:bool,target_children:0..2,child_names:[string],auto_name_animals:bool}: 保存生育及命名策略；同意生育须预先提供目标数量的不同名字。只处理原生触发事件，不增加孩子或跳过等待。",
        ["menu.text"]="{token:string,text:string,submit?:bool}: 向刚读过的原生命名菜单输入1..24字名字，可原生确认；不支持任意菜单状态改写。",
        ["strategy.profession"]="{skill:0..4,level:5|10,profession:0..29}: 持久保存职业方向（技能编号为游戏原生顺序），检查前后分支一致性；夜间遇到真实对应选项自动原生选择，不修改已有职业。未配置或冲突仍需模型选择",
        ["agent.status"]="{}: 玩家/伙伴队列与连续劳动阶段、原生等待、长期目标阻碍、记忆时间线/归档、模型请求与预算；区分等待和无任务",
        ["usage.read"]="{}: 今日模型预算、API报告Token、失败请求保留额度、剩余和请求大小上限；额度外部持久记录，读档不回退，不等同于人民币账单",
        ["player.recruit_companion"]="{npc}: 实际走近角色并通过Squad邀请同行，遵守当前招募设置和人数条件，核验伙伴存在；经营模式自动更新农务分工。不会传送NPC或修改好感",
        ["player.tap_tree"]="{output,location?:Farm,tapper?:(BC)105}: 根据原生树木数据选成熟树，安装真实树液器或收取指定已成熟产物；计时保持原生，安装不等于获得树脂",
        ["farm.maintenance"]="{enabled?:bool,scope?:string}: 农场整理摘要（分类计数、体力估算、保留物、剩余订单），省略scope不返回坐标；enabled暂停/恢复已有整理订单，不自动创建新的整理任务。scope返回最多32个详细目标。",
        ["farm.zones"]="{zones?:[{id:string,kind:crop|production|woodland|pasture|reserve,x:int,y:int,width:int,height:int,allow_trees?:bool}]}: 查询或原子替换农场分区列表，不重叠；先map.read观察。林区/牧草/保留区不清理；只有crop/production可授权树木整理。修改时玩家须空闲。",
        ["farm.cleanup"]="{request_id:string,mode?:run|pause,scopes?:[roads|courtyard|fields|general|all|zone:分区ID],reserve_stamina?:0..270,until?:HHMM<=2200,daily_limit?:0..120,remove_trees?:bool,bounds?:{x:int,y:int,width:int,height:int}}: 保存持久清理目标；bounds限定净空小块，仍保护活作物和保留区，自动分批选目标、工具、寻路、存货续做；默认清杂草/树枝/小石头，树木须分区allow_trees且remove_trees。默认不设目标数上限，until默认18点；体力预算由模型指定；程序告知待办农务消耗，不叠加隐藏预留；daily_limit仅用于明确指定的每日目标上限，0不设。为播种清地应直接使用farm.plan→work.run plant，不另建竞争清理单。跨天保留剩余量并暂停，模型用相同参数和request_id恢复后续作。相同request_id必须同参数，不重复创建；pause保留进度。AI暂停时不执行。当前执行角色为玩家，伙伴仍可独立承担已有农务/资源任务。",
        ["farm.production"]="{action?:read|uses|coverage|select|make|surplus,item?:QID,offset?:int,id?:候选id,recipe?:配方id,count?:int,request_id?:string,allow?:bool,reason?:string}: read按offset查生产/预留和准备方向；coverage查原生规则及未适配原因；uses查材料用途与解锁(每页12)；select选择一项投资或maintain不扩建；make按已知配方建立持续依赖目标；surplus明确授权今日材料余量出货，预留不解除。决策需reason。",
        ["farm.operating"]="{direction?:balanced|cashflow|low_labor,player_water_limit?:-1或0..9999,partner_water_limit?:0..96,reason?:string}: 设置统一经营方向和劳动容量，返回可用现金与实际/在途材料缺口",
        ["companion.configure"]="{enabled?:bool,name?:string,appearance?:Leah|Alex|Sam|Maru|Sebastian|Abigail}: 创建/配置自定义伙伴；外观仅素材引用，不招募村民",
        ["farm.business"]="{enabled?:bool,expand?:bool,budget_per_day?:-1或非负整数,keep_gold?:int,max_animals?:0..96,max_machines?:0..200,feed_days?:2..28}: 可选持续经营例行（并非工具权限开关）；budget_per_day默认-1无每日上限，keep_gold默认0。模型可以直接调用采购/生产工具而不启用此例行。日常照料、种植投资、饲料补给、机器投料收货、余量销售、按供给扩建畜舍与加工产能；预算共享，正常时间，不追逐成就",
        ["farm.business_status"]="{}: 实际经营账本、现金/待结算/在制品、产能投资选项、预计回收期依据与阻碍；待结算金额不可支出",
        ["player.acquire_animal"]="{type,name,location?:AnimalShop,budget,keep_gold}: 真实到牧场柜台选择动物、自动选已完工兼容畜舍并命名购买，核验原生动物和费用",
        ["player.procure"]="{location,shop,item,count,max_unit_price,budget,keep_gold,recipe?:bool,trade_item?:ID,trade_budget?:int,additional_reason?:string}: 按明确预算整备材料、真实前往商店并原生采购，自动收货关菜单；ClintUpgrade自动选择升级工具服务，按已读报价填目标工具ID、trade_item和trade_budget，一次执行取齐材料→到店→交工具，不拆成多次往返；缺货/闭店返回原因",
        ["shop.sources"]="{item,recipe?:bool}: 游戏数据中的潜在商店、准确室内地图与今日门禁时间；不是当前报价，采购时现场重新核价",
        ["services.read"]="{location?:原生室内地图名,npc?:人物原名}: npc查询返回真实位置、门禁、可达交谈站位、目的地图步数、跨图数与受阻条件。location查询返回真实入口开闭时间、今天是否可进与复查时间；不保证柜台有人。SeedShop是店内地图，Town只是室外；营业中仍需原生服务和报价校验",
        ["progress.pursue"]="{targets?:1..128个原生目标ID,enabled?:bool,budget_per_day?:-1或非负整数,keep_gold?:int,gift_value_per_day?:int,gift_value_limit?:int,income_shipping?:bool,income_keep_per_item?:0..999,nuts_per_day?:0..130,keep_nuts?:0..130,route?:community|joja}: 持久推进已绑定制作/烹饪、建筑、完美度分项、关系、钓鱼/蟹笼、献祭/Joja、修船、馆藏、交付、出货、地牢、锻造与街机目标；gift_value为礼物可售价值预算而非扣款，默认0仅聊天；算法备料和排队，按真实进度核验，每日金额预算先预留。暂停取消未执行依赖，未知后期目标仍明确阻碍",
        ["progress.dependencies"]="{id:成就/配方/任务/物品ID,depth?:1..8,limit?:10..600}: 展开原生证据依赖图、数量/品质/替代分支与具体工具入口，明确未适配和截断；只读不授予进度。献祭按包集中核对，仅缺项影响选种或准备出发/提交时读取；获得单个物品不触发重查，先对照已知清单与当前库存。",
        ["capabilities.read"]="{}: 27类能力的已接工具、角色、核验方式及明确缺口；存在工具不代表完整验收",
        ["memory.search"]="{query?:string,actor?:string,limit?:1..20,offset?:int}: 检索本存档已归档事件/回执，不含读档后的未来记录；返回证据ID和截断提示",
        ["memory.evidence"]="{id:string,offset?:int}: 按归档证据ID读取原文，每页最多4000字符；继续next_offset能读完整记录；不能访问本存档时间线之外的历史",
        ["map.scan"]="{actor_id?:string,offset?:int,limit?:1..120}: 指定角色当前地图完整对象/地形分页，含树木、作物和状态版本；不会把局部地图截断当资源不存在",
        ["player.eat"]="{slot:int}: 吃真实背包的一份普通食物，原生动画/恢复/消耗核验；保留物由高层补给政策决定",
        ["player.craft"]="{recipe:原生配方名,count?:1..99,goal_id?:string}: 连续制作指定批次，自动原生菜单/材料消耗/成品入包/统计核验；只用背包原料，缺料需先取货。为共同目标制作时传该目标goal_id，才能使用该目标预留材料；不能取消预留来绕过其他目标",
        ["player.cook"]="{recipe:原生配方名,count?:1..99,goal_id?:string}: 回已升级住宅厨房烹饪，使用真实背包原料与原生烹饪统计；目前需已解锁家中厨房。为共同目标烹饪须传该目标goal_id使用其预留材料",
        ["farm.select_seeds"]="{quote_token:string,items:[{item:商品QID,count:数量上限}],reason:string}: 对shop.read的真实报价与生长/劳动/预算依据作取舍；明确选种，算法可按实际产能缩减数量但不替换品种；空items表示暂不采购，已买过也可拒绝；追加用途统一写reason。每个quote_token仅接受一次，需再次选品时重新shop.read。不需另行启用投资政策；选择自动推进规划→采购→回田→播种浇水，无需再调用farm.plan、buy或travel；等待完成/受阻再决策；空items只拒绝采购，不启动其他工作，不直接扣钱或生成物品",
        ["shop.read"]="{offset?:int,limit?:1..100}: 读取当前已打开原生商店完整分页的实际货品、价格、货币、条件和库存；购买时逐字使用stock.item和trade_item/trade_count，不用背包旧工具ID代替升级商品ID；不远程打开商店",
        ["crab_pots.read"]="{}: 自有蟹笼、水域类型、真实产物和缺饵状态",
        ["player.crab_pots"]="{mode:place|tend,location?:地图ID,item?:目标蟹笼鱼QID,bait?:鱼饵QID,count?:0..40}: 算法选择合适海/淡水岸边放置真实蟹笼；tend收取原生产物并补饵，0处理当前地图全部。核验放置/投饵消耗与玩家捕获统计；须原生过夜生成捕获",
        ["fishing.options"]="{item:鱼QID,location?:地图ID}: 按真实时间、季节、天气、等级、原生解锁、鱼竿检查可钓地点；返回限制，不预测随机下一竿",
        ["player.fish"]="{item?:指定鱼QID,count?:1..20,reserve_stamina?:0..270}: 在当前可钓地图自动寻找可达岸边，真实蓄力/抛竿/咬钩/反馈控杆/收鱼；按Farmer原生捕获计数核验，次数/背包/体力/时间受限，特殊奖励菜单需继续处理；指定item只选择条件合格水域，count仍按实际所有捕获计数；定向收集用work.run(goal=fish,item,count)",
        ["player.collect_home_gifts"]="{}: 自动回到自己的住宅，读取真实礼包位置，选择可达相邻站位，原生领取一份礼包并核验入包；没有礼包时返回完成数量0。不读取普通箱子，不赠送物品，不需要坐标。经营模式自动处理。",
        ["player.read_mail"]="{count?:1..40}: 自动走到自家农场邮箱，逐封原生阅读、领取附件、接受附带任务、学习邮件配方；满包保留菜单，保存信件内容和实际解锁证据",
        ["player.watch_tv"]="{channel?:cooking|weather|fortune|tips|fishing}: 回家走近真实电视，选择当天实际可用频道、翻页阅读，记录节目和新增配方；无节目则正常退出，不远程授予配方",
        ["transport.read"]="{}: 读取真实巴士/船解锁、票价、司机与修船材料条件",
        ["player.transport"]="{route:desert|from_desert|island|from_island,budget?:int,keep_gold?:int}: 自动走到真实售票或回程触发点、按预算购票，等待原生乘坐动画并核验实际到达；不直接传送，缺前置或司机报告具体原因",
        ["player.repair_boat"]="{part:hull|anchor|ticket_machine}: 自动走近Willy船的对应部件，核验背包材料与预留后原生捐料；修复登记不代表已过夜竣工",
        ["orchard.read"]="{}: 当前地图真实果树、生长阻碍、成熟天数与果实",
        ["player.orchard"]="{mode:plant|harvest,location?:Farm,item?:果树苗QID,count?:int}: 自动选择满足原生间距、生长净空与通道的果树地块并原生种植；harvest走近摇树、实际走动收果核验，0收全部可达果树。满包停止要求存货",
        ["mastery.read"]="{}: 读取真实精通经验、可用精通点及五技能领取状态",
        ["player.treasure"]="{}: 当前地图自动走近真实非玩家宝箱，原生开箱/奖励菜单、核验物品或骷髅钥匙等原生能力，背包不足保留现场",
        ["island.walnuts"]="读取已加载岛屿地图的未收灌木/埋藏核桃、原生收集记录和随机掉落池",
        ["player.walnuts"]="{location,count?:0..30}: 高层核桃采集，自动找真实未收灌木或埋藏点、走近摇树/原生挥锄、捡取掉落和核验收集数；0表示该图全部可观察此类目标，不等于全岛谜题完成",
        ["volcano.read"]="读取当前火山层、冷却熔岩、开关与出口，不生成未知后续层",
        ["player.volcano_step"]="{mode:enter|advance|retreat}: 底层按当前地图计算可通行/可浇水/可碎石路线，走动踩开关和真实过层；长期行程调用work.run volcano_trip，避免LLM逐格调度",
        ["island.upgrades"]="读取原生姜岛鹦鹉建设、核桃余额、前置邮件和状态",
        ["player.island_upgrade"]="{location,upgrade,budget_nuts,keep_nuts?:0}: 按观察到的鹦鹉建设ID自动走近、原生付核桃、等待施工动画并核验完成；不包含GoldenParrot金币代找核桃",
        ["player.shoot"]="{location?:string,slot:int,x:int,y:int,count?:1..20,min_health?:int}: 已装弹普通弹弓按观察到的目标格原生蓄力发射、核验弹药消耗并释放；不保证命中/击杀，不改射击设置，仅支持非legacy瞄准。爆炸弹药限矿洞/火山且保护资产与旁人。",
        ["player.bomb"]="{location?:string,slot:int,x:int,y:int,retreat_x:int,retreat_y:int,min_health?:int}: 仅矿洞/火山，已在目标相邻处；先核对爆炸区资产和原生引信内可达安全撤离路径，再原生放一枚炸弹、立即按既定路线撤离、等待爆炸并核验。不在农场爆破，不重放已消耗炸弹。",
        ["player.darts"]="{seconds?:30..600}: 海盗夜沿原生路线开飞镖，或接管当前原生飞镖局；根据实际靶面瞄准/蓄力/释放，按原生301分清零和奖励记录判定成功。不会改分数、飞镖数或随机误差。",
        ["island.puzzles"]="{}: 姜岛宝石台/青蛙种植请求/水晶记忆洞/人鱼与飞镖核桃状态；不泄露未观察宝石鸟答案或未播放水晶序列。",
        ["player.island_puzzle"]="{puzzle:gem_shrine|crystals|gourmand,north_slot?:int,south_slot?:int,east_slot?:int,west_slot?:int}: 原生走访谜题。宝石台使用已观察方向对应的背包宝石；水晶洞只记录实际发光序列再原生走近按序重放；青蛙需岛农场成熟且未收获的要求作物，正常看展示剧情并核验请求计数。不会直接授予核桃；地面奖励需拾取。",
        ["shrines.read"]="{}: 原生配偶/待离婚/前任/孩子/夜怪状态及各神龛服务的真实费用和供品。",
        ["player.shrine"]="{mode:divorce|cancel_divorce|memory_wipe|doves|night_monsters|appearance,confirm:string,spouse?:string,enabled?:bool,budget?:int,keep_gold?:int}: 沿原生路线到离婚簿/神龛，选定问题后单次提交、核验付款供品和实际状态。confirm须与mode一致；离婚/取消须mode:观察到的配偶名且spouse精确一致。doves消耗五彩碎片移除孩子；memory_wipe花30000清除前任记忆；这些行为不可自动重试。appearance支付500打开原生外观菜单后另用player.appearance。离婚只登记，过夜才生效。",
        ["machines.read"]="{location?:string,x?:int,y?:int}: 读取已加载地图真实机器状态、原生输入条件/额外燃料/随机输出查询与回调声明；指定原点只读一台。",
        ["furniture.read"]="{}: 当前地图实际家具、精确物品/原点、方向、占用、桌面物与可移除状态。",
        ["player.furniture"]="{mode:move|pickup|place,location?:string,item:string,x?:int,y?:int,slot?:int,to_x?:int,to_y?:int,rotate?:0..3}: 原生拾取或放置家具；move绑定源物品和原点后拾取→旋转→原生落位；拒绝有桌面物/有人坐的家具及出口占位，失败保留物品归包。不生成家具。",
        ["appearance.read"]="{}: 原生人物外观、发型ID、当前编辑来源/可用箭头与染缸材料。",
        ["player.appearance"]="{hair?:int,skin?:0..23,accessory?:-1..29,hair_color?:[int],eye_color?:[int],shirt_color?:[int],pants_color?:[int]}: 已合法打开巫师外观或染缸编辑菜单时按原生控件修改核验并确认；颜色数组为[H,S,V]，均0..100百分比。染缸只改衣裤，不直接免费开启编辑。",
        ["player.dye"]="{slots:[int],shirt_color?:[int],pants_color?:[int]}: 已打开原生染缸，穿好可染服装，装入六色实际材料各一份，核验消耗→原生选色→确认；slots按红橙黄绿蓝紫顺序；颜色数组为[H,S,V]，均0..100百分比。",
        ["tailoring.read"]="{left_slot?:int,right_slot?:int}: 读取原生裁缝台配方、材料、持物与组合有效性；不生成或预测随机衣物。",
        ["player.tailor"]="{left_slot:int,right_slot:int}: 已打开原生裁缝台后装入实际材料，原生制作/染色/靴属性合并、等待动画、核验消耗和产物归包。每次制作一件。",
        ["forge.read"]="读取已打开原生锻造台的材料、有效性、煤渣费用及真实结果",
        ["player.forge"]="{left_slot,right_slot,count?:1..3,budget_shards,location?:Caldera}: 自动前往原生锻造台，装入真实武器/工具/戒指和材料、正常锻造动画、核验煤渣/材料/产物并回包；须已具备可达通路，随机附魔不保证结果",
        ["arcade.read"]="读取当前街机原生状态和通关统计，不修改进度",
        ["festival.read"]="{}: 读取原生日历中今天/近期传统节日的会场与入场时间，以及当天被动节日活动。传统节日按时player.travel到会场；被动节日到场后player.festival_visit。now.festival_calendar已提供的事实无需重复查询。",
        ["player.festival_visit"]="{activity:night_market|submarine|desert|trout|squid|desert_willy|desert_marlon|desert_rating|desert_shop|desert_statue,order_id?:string,budget?:0..2000,keep_gold?:int,tier?:1..4,casts?:1..20}: 当前会场原生参加；desert为问答/仙人掌/餐食/免费竞猜，desert_willy/desert_marlon仅接单，完整挑战用festival.desert_challenge；desert_rating领取已挣得评分奖，desert_shop打开蛋商店后shop.read/player.buy明确trade_item和trade_budget兑换，desert_statue仅矿洞真实雕像旁使用。夜市咖啡/人鱼，潜艇显式budget>=1000和鱼竿；钓鱼节真实捕鱼领奖，鱿鱼tier1..4，默认12次、最多20次抛竿。不保证获胜，22点后不新开，21:30停止新一轮捕鱼。",
        ["festival.desert_challenge"]="{challenge:willy|marlon,order_id?:string,target_level?:5..100,reserve_stamina?:0..270,until?:HHMM<=2200,max_food?:0..10}: 已在开放沙漠节后，原生接单→钓鱼并找威利交付领奖，或装备镐/武器入骷髅洞完成马龙目标、激活遇到的卡利科雕像并撤回找吉尔兑奖；默认深度40/截止19点，保存体力和返程时间。第三天只在实际宝箱出现时控杆寻金浮标。难度/随机性可能导致有限进展，未验证完成不会报成功。",
        ["player.arcade"]="{game:prairie|kart,mode:continue|new|deathless|progress|endless,seconds:60..7200,attempts:1..10,target_score?:50000}: 自动前往酒吧原生街机，状态驱动移动射击/跳跃，有限时间与重试；new/deathless明确重新开始草原王；只有原生通关统计新增才成功，endless核验自然结算提交分数达到target_score，不等于进度模式通关",
        ["player.mastery"]="{skill:0..4}: 自动前往已开放精通洞窟对应石碑，原生领取指定精通奖励，核验点数/技能登记/配方；不授予经验或解锁，预留奖励背包空位",
        ["player.read_book"]="{slot:int,item?:预期书籍QID}: 使用真实已持有书籍，原生动作消费一份并等待阅读动画；核验能力/经验/新配方，不直接增加统计",
        ["joja.read"]="{}: 读取真实会员、建设项目、影院与待施工状态；已打开发展表时读取原生价格",
        ["player.joja"]="{route:joja,mode:membership|project|cinema,project?:原生项目邮件ID,budget:int,keep_gold?:int}: 明确Joja路线后原生走访、对话选择和付款，核验扣款及原生申请；施工仍等待次日，不代替互斥路线选择",
        ["player.place_facility"]="{item:设备物品ID,location?:Farm,goal_id?:string,from_x?:int,from_y?:int}: 自动为携带的设备选合法空位；已有普通箱子、空闲熔炉/回收机可同时指定观察过的from_x/from_y，单机农场迁到工业区，保留同一设备和箱内物品，不需另造。工业区箱子与加工机分列留通道；目标位置不足先清工业区，不在他处随手摆。洒水器按田区模块放置；保护作物/门口/通路。",
        ["order_donations.read"]="{}: 读取原生特殊订单投递箱、当前接受的背包物品、实际计数/期限",
        ["player.order_donate"]="{order:实际订单ID,dropbox:实际投递箱ID}: 自动跨图走到原生投递箱，按原生条件投递背包合格非预留物品，核验守恒并确认；回执不把单次投递伪称整项订单完成",
        ["player.ship_items"]="{items:[{item:物品ID,count:1..999,quality?:最低品质}]}: 明确调用随时真实执行，不因时间或空槽延后；基础材料受经营储备保护。自动回农场出货箱，原生菜单按清单数量出货并保留其他数量/预留物资；核验箱子和背包，次日才入账",
        ["player.attach"]="{tool_slot:int,slot?:int,mode?:attach|detach}: 原生背包给鱼竿/弹弓装配饵料、浮标或弹药，detach卸下原生顺序第一个附件；旧附件回包并核验守恒，不改变耐久或物品数量",
        ["farm.tools"]="{}: 读取镐斧水壶等级、农场大障碍所需等级、升级中/可领取状态与下一步；升级须实际铁匠报价和预算",
        ["equipment.read"]="{}: 读取当前戒指/鞋帽服装/精通饰品、工具附件与背包",
        ["player.equip"]="{target:left_ring|right_ring|boots|hat|shirt|pants|trinket,mode?:equip|remove,slot?:int}: 原生背包装备更换，旧装备归包并核验；卸下需要空位",
        ["quest_board.read"]="{}: 读取实际已打开每日/特殊/齐先生任务板的任务条件和可接取状态",
        ["player.accept_quest"]="{id:刚读取的任务ID}: 在实际任务板选择指定任务，核验真实日志/特殊订单新增",
        ["buildings.read"]="{}: 真实农场建筑精确类型/原点、室内、动物门、皮肤条件及拆除占用阻挡。",
        ["gates.read"]="{}: 当前地图围栏/门真实坐标、耐久和开关状态。",
        ["player.animal_door"]="{type:string,x:int,y:int,open:bool}: 绑定buildings.read的畜舍类型和原点，走近动物门设置明确状态并核验；重复同状态不切换。",
        ["player.gate"]="{location?:string,x:int,y:int,open:bool}: 走近已观察围栏门，原生开关并核验；重复同状态不切换。",
        ["player.building"]="{mode:move|demolish|paint|skin,type:string,x:int,y:int,to_x?:int,to_y?:int,confirm?:string,skin?:string,region?:0..2,hue?:0..360,saturation?:0..75,lightness?:int}: 已打开原生木匠选择菜单；绑定建筑类型与原点。搬迁先检查规划区域/净空/前院，原生校验后移动同一建筑。拆除必填confirm=demolish:类型:x,y且拒绝住宅/动物/储物/非空室内。涂装使用原生区域范围，皮肤只能使用真实解锁ID（空串默认）。",
        ["animals.read"]="{}: 实际农场动物ID、种类、主人、位置、畜舍、照料、繁育和出售报价",
        ["player.animal"]="{id:真实动物ID,mode:rename|sell|move_home|reproduction,name?:string,min_price?:int,home_x?:int,home_y?:int,enabled?:bool}: 自动寻找并走近指定自有动物，通过原生菜单改名/明确最低价出售/迁居到指定畜舍/繁育设置并核验",
        ["player.geodes"]="{item?:限定矿球ID,count?:1..40,budget:int,keep_gold?:int}: 已打开铁匠加工菜单后连续原生开矿球，每颗25金，保留产物空间并核验消耗与结果；不跳过动画",
        ["animal_shop.read"]="{}: 读取实际动物商店可购买种类/价格/条件及畜舍容量",
        ["player.buy_animal"]="{type:实际商店种类,name:唯一名称,budget:int,keep_gold?:int}: 已打开动物商店后按原生流程选种类/possible_variants中的具体品种、可容纳畜舍、命名付款；随机变种付款前最多12次原生重选，核验实际品种与入住",
        ["player.upgrade_backpack"]="{target_slots:24|36,budget:int,keep_gold:int}: 自动到SeedShop独立BuyBackpack点，打开原生报价并确认Purchase，一次只升一档：12→24花2000金，24→36花10000金。明确目标档防止重复购买；已达标不扣钱。可接续已打开的Backpack问句，核验实际扣款和增加12格；不是皮埃尔商品列表。",
        ["player.upgrade_house"]="{budget:int,keep_gold?:int}: 按当前房屋等级自动走到木匠、核对原生报价和材料、确认升级，核验真实扣料开工；不跳过工期",
        ["player.mine_access"]="{mode:enter|skull|leave|elevator,level?:int}: 自动走到真实入口/返程梯/电梯并通过原生菜单换层；电梯仅已解锁5层倍数，普通入口到1层",
        ["player.bundle"]="{bundle:原生献祭ID,budget?:int,keep_gold?:int}: 自动到社区中心或废弃Joja实际纸条、打开指定收集包，按品质和原生数量提交齐全材料并领取奖励；金库需显式预算，普通献祭预算0。缺项返回实际缺口，原生修复剧情是后续事件",
        ["construction.read"]="{blueprint?:原生建筑ID}: 阶段农场查询Silo/Coop/Barn可在出门前预览真实材料、库存和小块净空；clearance.cleanup用于farm.cleanup。木匠菜单中读取真实图纸/预算/工期及合法位置；预览不等于开工",
        ["player.build"]="{blueprint:观察到的图纸ID,budget:int,keep_gold?:int}: 已原生打开木匠菜单后自动选址/升级原建筑，真实扣材料金币并跟踪开工；预算必填，不拆除占地物",
        ["player.donate_museum"]="{item?:QID,count?:int}: 在已原生打开的博物馆捐赠菜单自动选择未捐物品与空展位，实际消耗和馆藏核验；count=0捐全部允许物品",
        ["player.collect_reward"]="{}: 当前已观察的原生奖励菜单逐项领取（非普通箱子），按原生规则入包/学习/获取特殊奖励；满包保留菜单并报告阻碍，绝不清空或丢弃奖励",
        ["player.service"]="{location:string,service?:shop|tailor|dye|build|upgrade_house|upgrade_tools|animals|geodes|claim_tool|museum_donate|museum_reward|daily_quests|special_orders|qi_orders,purpose?:manage,shop?:商店ID,blueprint?:建筑ID,budget?:int,keep_gold?:int}: 沿真实路线前往并查找地图服务柜台，原生交互/普通对话/选择已指定服务；shop需shop ID；build默认先核对随身材料及资金；仅管理现有建筑时purpose=manage跳过购建预检，可指定blueprint/budget/keep_gold，条件不足不前往。核验实际商店/服务菜单打开，claim_tool核验原生归还。只打开服务不表示已完成购买或建造",
        ["player.machine"]="{mode:load|collect,location?:string,machine?:machines.read返回的设备ID如(BC)13,item?:原料ID,count?:0..100,goal_id?:string,output?:目标产物ID}: count是处理机器台数上限，不是矿石/原料数量；0遍历全部符合条件设备，实际台数见completed。整备按现有材料和空闲机器的原生规则安排可完成的台数；材料耗尽后保留实际进度，不要求凑齐上限。忙碌机器不重复投料。逐台接近后原生消耗/收货并核验，投料完成不等于产物出炉；缺料/满包须补给",
        ["player.care"]="{mode?:pet|milk|shear|feed,count?:0..100}: 自动到真实动物所在地，逐只接近并原生抚摸/挤奶/剪毛/筒仓取草与食槽放草，0处理所有符合条件动物；需要真实工具、体力与背包，夜间停止；原生产物/照料状态核验",
        ["player.claim_reward"]="{quest_id:string}: 自动打开原生日志、找到已完成未领奖任务或订单、点击领取金币奖励、核验收入与已领取状态；不会直接设置完成或加钱",
        ["player.social"]="{npc:原生人物名,mode?:talk|greet|gift|deliver|relationship,item?:预期物品ID,slot?:int,quest_id?:string}: 自动跨图寻找并接近真实NPC，原生聊天/送礼/任务交付；送物需slot，交任务需活动quest_id。deliver支持已携带的普通委托物品，slot须为足量同叠物品；按原生要求扣量并保留其它预留，不为交付自动改动背包，缺物先实际取货再读取新slot；采集/钓鱼/杀怪达标汇报及失物归还可不传slot。交付须同时核验任务完成和正确扣量，冲突委托先处理优先级。介绍任务用greet和quest_id，progress.read提供remaining_npcs与talked_today；已认识的指定介绍对象或当天已聊天返回already_satisfied，不增加进度。自主模式社交须对应尚未完成的任务对象、生日、有效礼物或已设置关系目标；拒绝后依现场候选调整，不重复猜对象。普通对话自动翻页，分支选择保留；gift/relationship仍受整备partial_delivery限制，暂缓，不反复换slot重试",
        ["orders.read"]="{}: 读取实际特殊订单每个目标的索引/条件/进度/失败条件/期限；投递与新采集、钓获、出货计数分别处理。",
        ["player.find_lost_item"]="{quest_id:已观察任务ID}: 自动走到原生失物地点，寻找已生成的真实任务物品、走近拾取及确认提示，按itemFound和入包核验；不会生成失物或更改任务标记。",
        ["player.combat"]="{order_id?:特殊订单ID,objective?:目标索引,quest_id?:已观察讨伐任务ID,count?:0..50,min_health?:20..200}: 指定quest_id时优先真实目标敌人且按该任务计数；选择背包近战武器，当前地图持续接近/原生挥击/换目标；0清理当前已出现怪物，原生击杀归属核验，低生命或无伤害停止请求撤退/换策略；不宣称已有全部敌种战术",
        ["player.mine_descend"]="{}: 当前矿层自动找到已揭露且可达的真实梯子，走近原生交互并核验换层；未发现梯子先采矿/战斗，不直接生成通道或改层数",
        ["player.buy"]="{shop:string,item:当前shop.read的stock.item原样ID,count:int,max_unit_price:int,budget:int,keep_gold?:int,currency?:0|1|2|4,keep_currency?:int,trade_item?:ID,trade_budget?:int,additional_reason?:string}: 当前原生商店连续采购；count为购买次数，支持配方学习、ClintUpgrade升级启动、金币/节日积分/赌场币/齐钻及物品兑换，核验真实消耗和原生结果。默认金币，其它货币须显式指定currency和保留额；兑换需trade_item与trade_budget。配方或升级一次只买1份；升级买报价中的目标工具，不传背包旧工具ID；按trade_item/trade_count持料并明确trade_budget，缺料不重复尝试。自定义购买回调需专属核验",
        ["storage.policy"]="{auto_expand?:bool,max_shared_chests?:0..32,wood_budget_per_day?:0..999}: 设置并读取自动扩容政策，默认最多4个共享箱/每日100木材；始终通过原生制作放置，预算与目标材料保护生效",
        ["storage.configure"]="{location?:string,x:int,y:int,role:output|none}: 给已观察的真实玩家箱设置同行收货/取货标记；不转移物资；work.run(goal=withdraw,item=ID,count=数量,quality=最低品质)自动去共享箱取货",
        ["farm.autonomy"]="{enabled?:bool,budget_per_day?:-1或非负整数,keep_gold?:int,plots?:1..96,max_daily_manual_water?:-1或0..9999,priority?:income|collection|low_labor,shop?:SeedShop,location?:SeedShop}: 持续每日按实际现金与现场报价重新投资，自动采购/布局/取种/播种，失败保留原因；默认关闭",
        ["farm.economy"]="{budget?:int,keep_gold?:int,plots?:1..96,max_daily_manual_water?:-1或0..9999,priority?:income|collection|low_labor}: 真实农场快照+今天shop.read观察报价，后台计算混合种植/采购/预留/照料负担，返回plan_id；不先花钱",
        ["farm.economy_status"]="{plan_id:string}: 查看后台经济规划及条件现金流；过日或读档必须重算",
        ["farm.execute"]="{plan_id:string}: 幂等把规划的采购/共享箱取种子/实际布局播种接入队列，真实预算/供货/占地再次核验",
        ["farm.plan"]="{seed?:物品ID,fertilizer?:已持有作物肥料ID,count?:1..96,max_daily_manual_water?:-1或0..9999,require_scarecrow?:bool,priority?:income|collection|low_labor}: 仅为已经持有的未种种子生成方案；尚未买种时用farm.select_seeds一次授权采购播种链，不先回田farm.plan。已有种子在农场/温室按真实可达地形生成地块方案，为住宅保留门前院子、建筑缓冲和服务道路，再选紧凑田块；保护出入口、工作站位，架子作物检查种下后可达性；返回plan_id，work.run(goal=plant,plan_id=...)先整块清障，再分批翻土、播种、浇水和补水。读取已施肥料/职业/临水水稻与跨季生长条件，返回最多3个排序方案和收获/次日现金预测；当前不采购种子、不优化机器加工，不把预测当实收。",
        ["perfection.read"]="{}: 原生完美度11类实绩、权重、关联目标、原生总分和豁免券分开读取；不是平台成就核验",
        ["progress.catalog"]="{kind?:string,view?:summary|detail,series?:string,next_only?:bool,missing_only?:bool,offset?:int,limit?:1..80}: 原生目标分页，默认summary；成就用kind=achievement,next_only=true按独立系列下一档。详情view=detail或progress.dependencies id；未知不猜。献祭默认missing_only=true：排除已完成包，只列库存尚缺项；ReadySlots已备齐待提交不再采集，SlotsToCollect是仍需补的种类数，Missing是可选候选，非全部必收。仅首次规划/换季集中读取，整理物资/准备献祭才核对相关包，勿逐物品或换日重查；仅审计才missing_only=false。",
        ["plan.read"]="{}: 持续任务队列、revision、双角色独立状态和真实回执；queued不是完成",
        ["plan.submit"]="{submission_id:string,expected_revision:int,tasks:[{id:string,actor:player或真实actor_id,tool:string,args:{},after?:[任务id],sequence_after?:[任务id],location?:string,day?:绝对day,not_before?:HHMM,deadline?:HHMM,purpose?:string}]}: 一次提交1到24步，允许player动作与companion.assign；同角色互斥但不按提交顺序自动依赖；必须用after声明先到商店再购买等真实前置，独立任务可越过等待中的任务，不同角色并行。当前日默认，最远7天；跨地图后动作写明location；未观察的参数先查询。重复submission_id幂等。声明受阻时返回queued_with_rejections并保留独立任务，rejected列明未执行项；after是真实成功依赖，sequence_after只保持顺序，前一步结束后检查自身条件执行。",
        ["plan.cancel"]="{ids:[任务id]}: 取消指定任务；保存开始后不可取消。失败后取消受阻旧计划，再根据真实状态提交新任务",
        ["plan.archive"]="{}: 清理已结束且不再被依赖的任务记录，保留在用依赖与全局核验计数",
        ["day.routine"]="{enabled?:bool,assignments?:{orchard?:player,mail?:player,cooking_tv?:player,crab_pots?:player,water?:角色ID,harvest?:角色ID,feed?:角色ID,pet?:角色ID,milk?:player,shear?:player,animal_collect?:player}}: 保存跨日农务分工；每晨按真实缺项生成独立角色队列，无需模型重复派同样农活，首次默认未启用",
        ["day.read"]="{}: 今日农务、任务、材料缺口、可达工作候选与时间/体力预算；每批完成自动刷新",
        ["day.plan"]="{priorities:[string],resources?:[{item:string,count:int,purpose:string}]}: 保存1至8项优先事项和最多8项目标库存（总量，非增量）；按实际库存核验",
        ["world.read"]="{}: 日期、环境、农场、伙伴actor_id及真实candidates、共同目标",
        ["map.read"]="{actor_id?:player或真实伙伴ID,x?:int,y?:int,radius?:1..20}: 指定角色所在地图局部格子、障碍、作物、矿物、交互、真实出口；坐标可用于移动与操作",
        ["inventory.capacity"]="{}: 背包/共享仓库逐格物品、可处置数量、保护量、腾格预测和有效播种方案。只是查询，未销毁。",
        ["player.discard"]="{source:backpack|storage,location?:地图,x?:箱子横坐标,y?:箱子纵坐标,slot:int,item:QID,quality:int,count:int,expected_stack:int,reason:string}: 自主选择原生垃圾桶销毁未预留普通物品，不可恢复。先inventory.capacity取实时槽位与堆数，状态变化拒绝。部分销毁通常不腾格；仓库销毁仅腾仓库格。工具/任务物/已承诺材料受保护。仓库自动走近打开，通过原生菜单取出销毁；记录完整前后快照与销毁数量。",
        ["inventory.read"]="{}: 玩家背包slot、ID、数量、工具；含手持物",
        ["query.read"]="{id?:string,offset?:int,count?:1..40}: 不传id分页列出未交付观察，传id读取查询回执后续页，沿next使用；原始完整结果保留，不重复执行原查询",
        ["knowledge.search"]="{query?:string,queries?:[string],kind?:string,id?:string,purpose?:string,limit?:int,offset?:int}: 模型自选词查询；精确ID优先，按百科范围筛选，批量最多6词；结果带来源/匹配原因/续读入口。百科售价不是原生采购报价",
        ["knowledge.get"]="{query?:string,id?:string}: 百科详细证据与实时条件",
        ["goal.requirements"]="{id:string}: 已有百科物品/配方条目的需求与现有库存",
        ["goal.rules"]="{item?:物品或配方ID,offset?:int}: 分页查询真实配方、原料、设施、解锁及解析覆盖缺口；解析不等于有能力执行。",
        ["goal.run"]="{id:共同目标ID,mode?:run|pause}: 持续按依赖采集/取料/制作/烹饪/加工；无需模型重复下发子步骤。失败保留目标，相关事实变化才重算并返回阻碍，pause保留目标且取消其待执行任务，正在执行需action.cancel",
        ["goal.create"]="placed的count是地点内目标总量，已有设施先看assets；同一未完成目标换request_id重试仍复用原目标，不重复预留；只有明确追加数量才指定additional:true。{request_id:string,entity:物品ID或craft:配方名或cook:菜名,count?:int,quality?:0|1|2|4,allow_new_facilities?:bool,additional?:bool,completion?:owned|crafted|cooked|placed,purpose?:string,run?:bool}: 幂等创建持久目标；建议run:true一轮创建并启动，原生配方展开依赖、整备并续作。返回的Id不同于request_id，后续暂停/查询只使用返回Id，不猜",
        ["goal.prepare"]="{id:共同目标ID}: 根据真实库存生成下一批可执行任务（共享箱取料、普通资源收集、原生制作）；返回tasks可直接交plan.submit；每批后重新核算，未接通路线返回gaps",
        ["progress.missing"]="{}: 按原生Data/Achievements列出未完成条目的名称、描述与ID；不等同于平台全成就检查",
        ["progress.roadmap"]="{}: 原生成就、实际技能与下一阶段建议；建议不是已经完成的成就，按季节与前置条件并行安排",
        ["progress.read"]="{}: 玩家原生任务、技能、配方计数、邮件、成就；不是Steam成就证明",
        ["work.run"]=ToolSpecs.Contract(),
        ["player.work"]="{skill:water|till|plant|fertilize|harvest|clear|chop|break_clump|clear_dead|forage,slot?:int,tiles:[{x:int,y:int}]}: 最多36格同图农活/资源收集（clear支持石块用镐、树枝用斧、杂草用镰刀；clear_dead仅镰刀清理枯死作物，不清理活苗；forage仅拾取真实野生采集物）；自动寻路、工具动画、逐格核验；避免每格请求模型",
        ["player.move"]="{x:int,y:int,location?:明确地图}: 原生寻路走到当前地图目标；返回动作ID",
        ["player.travel"]="{location:string}: 按实际出口/建筑门前往已加载地点；锁门会失败",
        ["player.use_tool"]="{slot:int,x:int,y:int}: 使用实际工具击打相邻格，保留动画与原生结算",
        ["player.interact"]="{x:int,y:int,slot?:int}: 邻格原生交互，如收获、NPC、机器、门、矿梯",
        ["player.place"]="{slot:int,x:int,y:int}: 使用真实持有的种子/可放物品，原生判定及消耗",
        ["player.ship"]="{slot:int}: 在真实农场出货箱旁，将指定槽位整叠可售物品投入出货箱；次日原生结算，不提前加钱",
        ["player.sleep"]="{reason:string,defer:[string]}: "+ToolSpecs.SleepDescription,
        ["menu.read"]="{}: 原生菜单文本、可选响应、组件id、token、手持物；不使用截图；业务菜单另附 business 字段（专用执行器与蓝图/商品/价格清单），按其指示改用对应 player 工具",
        ["menu.open"]="{page:inventory|crafting|journal}: 打开相应原生菜单",
        ["menu.choose"]="{token:string,id:string,right?:bool,goal_id?:string,purchase?:与player.buy相同的明确预算参数}: 原生菜单选择；locked不可用，制作复用player.craft/cook校验和执行，购买必须purchase与所选报价匹配并交player.buy。无效果返回menu_no_effect，同一token/id第三次执行层停机；手持物不得丢弃，业务菜单请用对应player工具。排队不代表完成",
        ["menu.scroll"]="{direction:up|down}: 原生菜单滚动一页",
        ["menu.close"]="{}: 仅当原生允许安全关闭且无手持物时关闭",
        ["companion.assign"]="{actor_id:string,skill:string,target_id?:string,destination?:string,seconds?:int}: travel 必须带 destination，只负责到达；mine/water/harvest/forage/clear/collect/pet/till/plant/feed/tend/buy/ship/gift/refill/deposit 必须带当前 world.read 候选的 target_id；劳动不能用 destination 代替目标。follow/stay 切换模式，guard/rest/fish 可带 seconds。跨图劳动分两轮：travel 成功→读取新候选→派劳动。",
        ["action.status"]="{id:string}: 动作真实进度和前后证据；也接受 plan 的任务 id，排队状态不是完成",
        ["action.cancel"]="{id:string}: 取消尚可取消的动作，已消耗物资不回滚",
        ["player.stroll"]="{seconds:1..60}: 在当前地图内部随机散步，远离出口，不跨地图；明确安排闲逛时使用；可提前规划后续活动，串行衔接",
        ["agent.wait"]="{seconds:1..60,leisure?:bool}: 等待游戏进展，期间不重复请求模型；闲逛/偷懒用leisure:true会排入原生散步，营业/任务等待用false保持静候",
        ["agent.pause"]="{reason:string,defer:[string]}: "+ToolSpecs.SleepDescription
    };
    internal static string Text(JsonElement a,string k,string fallback="")=>a.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??fallback:fallback;
    internal static int Number(JsonElement a,string k,int fallback=0)=>AgentNumbers.Read(a,k,fallback);
    public object Execute(string tool,JsonElement args) => mod.WithExecutionContract(ExecuteCore(tool,args));
    private object ExecuteCore(string tool,JsonElement args) {
        if(!Context.IsWorldReady || Context.IsMultiplayer)throw new InvalidOperationException("single_player_world_required");
        if(!Catalog.ContainsKey(tool))throw new InvalidOperationException("unknown_tool");
        mod.ValidateToolDeclaration(tool,args);
        mod.ValidateSeedPurchase(tool,args);
        if((IsPlayerMutation(tool)&&mod.WorkActorBusy("player")) || tool=="companion.assign"&&mod.WorkActorBusy(Text(args,"actor_id")))throw new InvalidOperationException("actor_owned_by_work_job_cancel_or_wait");
        if(tool.StartsWith("menu.") && tool!="menu.read" && player.Busy && !player.NeedsMenuChoice)throw new InvalidOperationException("player_busy");
        if(tool is "player.use_tool" or "player.place" or "player.interact" or "player.work") {
            IEnumerable<JsonElement> targets=tool=="player.work" && args.TryGetProperty("tiles",out var tiles) && tiles.ValueKind==JsonValueKind.Array?tiles.EnumerateArray().ToArray():new[]{args};
            if(targets.Any(t=>mod.AgentTileBusy(Game1.currentLocation.NameOrUniqueName,Number(t,"x",-1),Number(t,"y",-1))))throw new InvalidOperationException("target_claimed_by_companion");
        }
        if(tool is "player.sleep" or "agent.pause")mod.CheckAgentSleep(args);
        return tool switch {
            "farm.tools"=>mod.ReadToolDevelopment(),"farm.cleanup"=>mod.ConfigureCleanup(args),"farm.zones"=>mod.ConfigureFarmZones(args),"farm.maintenance"=>mod.ConfigureFarmMaintenance(args),
            "farm.production"=>mod.ProductionTool(args),
            "farm.operating"=>mod.ConfigureOperating(args),
            "companion.configure"=>mod.ConfigurePartner(args),
            "farm.business"=>mod.ConfigureBusiness(args),"farm.business_status"=>mod.ReadBusiness(args),
            "services.read"=>Text(args,"npc").Length>0?mod.SocialAccess(Text(args,"npc")):Text(args,"location").Length>0?mod.ServiceHours(Text(args,"location")):mod.KnownServiceHours(),
            "shop.sources"=>PlayerExecutor.ShopSources(Text(args,"item"),args.TryGetProperty("recipe",out var recipe)&&recipe.GetBoolean()).Select(s=>new{s.Shop,s.Location,hours=mod.ServiceHours(s.Location)}),
            "perfection.read"=>PerfectionProgress.Read(),"progress.pursue"=>mod.ConfigureProgressCampaign(args),"progress.dependencies"=>mod.ReadProgressDependencies(args),"capabilities.read"=>CapabilityCatalog.Read(),"progress.catalog"=>mod.AgentProgressCatalog(args),
            "memory.search"=>mod.ReadAgentMemory(args),
            "memory.evidence"=>mod.ReadMemoryEvidence(args),
            "map.scan"=>mod.ScanMap(args),
            "farm.autonomy"=>mod.ConfigureFarmInvestment(args),"farm.economy"=>mod.PlanFarmEconomy(args),"farm.economy_status"=>mod.ReadFarmEconomy(args),"farm.execute"=>mod.ExecuteFarmEconomy(args),"farm.plan"=>mod.PlanFarm(args),
            "storage.configure"=>mod.ConfigureStorage(args),"storage.policy"=>mod.ConfigureStoragePolicy(args),
            "beach.read"=>PlayerExecutor.ReadBeach(),"family.read"=>mod.ReadFamily(),"strategy.family"=>mod.SetFamilyPolicy(args),
            "strategy.profession"=>mod.SetProfessionPolicy(args),
            "agent.status"=>mod.ReadAutonomyDiagnostics(),"usage.read"=>ModelRequestBudget.Status(),
            "orchard.read"=>PlayerExecutor.ReadOrchard(),"island.walnuts"=>PlayerExecutor.ReadWalnuts(),"volcano.read"=>PlayerExecutor.ReadVolcano(),"island.upgrades"=>PlayerExecutor.ReadIslandUpgrades(),"forge.read"=>PlayerExecutor.ReadForge(),"arcade.read"=>PlayerExecutor.ReadArcade(),"festival.read"=>PlayerExecutor.ReadFestivals(),
            "mastery.read"=>PlayerExecutor.ReadMastery(),"transport.read"=>PlayerExecutor.ReadTransportation(),"joja.read"=>PlayerExecutor.ReadJoja(),"order_donations.read"=>PlayerExecutor.ReadOrderDonations(),"equipment.read"=>PlayerExecutor.ReadEquipment(),"island.puzzles"=>PlayerExecutor.ReadIslandPuzzles(),"shrines.read"=>PlayerExecutor.ReadShrines(),"machines.read"=>PlayerExecutor.ReadMachines(args),"appearance.read"=>PlayerExecutor.ReadAppearance(),"furniture.read"=>PlayerExecutor.ReadFurniture(),"tailoring.read"=>PlayerExecutor.ReadTailoring(args),"quest_board.read"=>PlayerExecutor.ReadQuestBoard(),"animals.read"=>PlayerExecutor.ReadAnimals(),"buildings.read"=>PlayerExecutor.ReadBuildings(),"gates.read"=>PlayerExecutor.ReadGates(),"animal_shop.read"=>PlayerExecutor.ReadAnimalShop(),"construction.read"=>mod.ReadFarmConstruction(args),"shop.read"=>mod.ObserveShop(args),"farm.select_seeds"=>mod.SelectSeeds(args),
            "tools.lookup"=>AgentToolDiscovery.Lookup(Catalog,args),"plan.read"=>mod.AgentPlanRead(),"plan.submit"=>mod.AgentPlanSubmit(args),"plan.cancel"=>mod.AgentPlanCancel(args),"plan.archive"=>mod.AgentPlanArchive(),
            "day.routine"=>mod.ConfigureDailyRoutine(args),"day.read"=>mod.AgentDailyRead(),"day.plan"=>mod.AgentDailyPlan(args),
            "crab_pots.read"=>PlayerExecutor.ReadCrabPots(),"fishing.options"=>mod.ReadFishingOptions(args),"world.read"=>mod.AgentWorld(),"map.read"=>ReadMap(args),"inventory.read"=>Inventory(),"inventory.capacity"=>mod.ReadCapacityOptions(),
            "query.read"=>mod.ReadQueryResult(args),
            "context.read"=>mod.ReadContextSection(args),
            "knowledge.search"=>mod.SearchPlanningKnowledge(args),
            "knowledge.get" or "goal.requirements"=>mod.Knowledge.Query(Text(args,"query"),Text(args,"id") is {Length:>0} id?id:null),
            "goal.rules"=>mod.GoalRuleCoverage(args),"goal.run"=>mod.AgentGoalRun(args),"goal.create"=>mod.AgentGoalCreate(args),"goal.prepare"=>mod.AgentGoalPrepare(args),
            "progress.read"=>Progress(),"progress.roadmap"=>mod.AgentProgression(),"progress.missing"=>Game1.achievements.Where(a=>!Game1.player.achievements.Contains(a.Key)).Select(a=>new{id=a.Key,name=a.Value.Split('^')[0],native_definition=a.Value,source="Data/Achievements"}).ToArray(),
            "orders.read"=>Game1.player.team.specialOrders.Select(o=>new{id=o.questKey.Value,state=o.questState.Value.ToString(),deadline=o.dueDate.Value,objectives=o.objectives.Select((x,i)=>OrderRules.Describe(x,i)).ToArray()}).ToArray(),
            "work.run"=>mod.StartManagedWork(args),
            "festival.desert_challenge"=>mod.StartDesertChallenge(args),
            "player.festival_visit"=>player.Start(tool,args),
            "player.discard" or "player.collect_home_gifts" or "player.recruit_companion" or "player.tap_tree" or "player.acquire_animal" or "player.procure" or "player.find_lost_item" or "player.beach" or "player.crab_pots" or "player.treasure" or "player.walnuts" or "player.volcano_step" or "player.shoot" or "player.bomb" or "player.darts" or "player.island_puzzle" or "player.shrine" or "player.furniture" or "player.dye" or "player.appearance" or "player.tailor" or "player.forge" or "player.island_upgrade" or "player.arcade" or "player.read_mail" or "player.watch_tv" or "player.transport" or "player.repair_boat" or "player.read_book" or "player.mastery" or "player.orchard" or "player.joja" or "player.place_facility" or "player.ship_items" or "player.order_donate" or "player.equip" or "player.attach" or "player.accept_quest" or "player.animal" or "player.geodes" or "player.buy_animal" or "player.upgrade_house" or "player.upgrade_backpack" or "player.mine_access" or "player.bundle" or "player.building" or "player.animal_door" or "player.gate" or "player.build" or "player.donate_museum" or "player.collect_reward" or "player.service" or "player.machine" or "player.claim_reward" or "player.care" or "player.social" or "player.combat" or "player.mine_descend" or "player.fish" or "player.buy" or "player.craft" or "player.cook" or "player.eat" or "player.work" or "player.stroll" or "player.move" or "player.travel" or "player.use_tool" or "player.interact" or "player.place" or "player.sleep" or "player.ship"=>player.Start(tool,args),
            "menu.text"=>menus.EnterText(args),"menu.read"=>menus.Read(),"menu.open"=>menus.Open(Text(args,"page")),"menu.choose"=>menus.Choose(args),
            "menu.scroll"=>menus.Scroll(Text(args,"direction")),"menu.close"=>menus.Close(),
            "companion.assign"=>mod.AgentCompanion(args),
            "action.status"=>mod.AgentReceipt(Text(args,"id"),false),"action.cancel"=>mod.AgentReceipt(Text(args,"id"),true),
            "agent.wait"=>Wait(Number(args,"seconds",1)),"agent.pause"=>Pause(Text(args,"reason","模型请求暂停")),
            _=>throw new InvalidOperationException("unknown_tool")
        };
    }
    private object Wait(int seconds){int actual=mod.AgentWait(seconds);return new{status="waiting",seconds=actual,note="按原生时间限制等待长度，深夜前重新决策"};}
    private object Pause(string reason)=>mod.ModelRequestedStop(reason);
    internal static object ItemInfo(Item? item)=>item==null?new{empty=true}:(object)new{id=item.QualifiedItemId,name=item.DisplayName,count=item.Stack,quality=item.Quality,kind=item.GetType().Name,upgrade_level=item is Tool tool?(int?)tool.UpgradeLevel:null,water_left=item is StardewValley.Tools.WateringCan can?(int?)can.WaterLeft:null};
    internal static object Inventory()=>new{selected=Game1.player.CurrentToolIndex,items=Game1.player.Items.Select((v,i)=>new{slot=i,item=ItemInfo(v)}).ToArray()};
    private object Progress()=>new{social=SocialObservation.Read(Game1.player),social_availability=mod.SocialAvailability(),scope="native Farmer and team; platform achievements not verified",achievements=Game1.player.achievements.ToArray(),
        crafting=Game1.player.craftingRecipes.Pairs.ToDictionary(p=>p.Key,p=>p.Value),cooking=Game1.player.cookingRecipes.Pairs.ToDictionary(p=>p.Key,p=>p.Value),
        skills=new{farming=Game1.player.FarmingLevel,mining=Game1.player.MiningLevel,fishing=Game1.player.FishingLevel,foraging=Game1.player.ForagingLevel,combat=Game1.player.CombatLevel},
        shipped=Game1.player.basicShipped.Pairs.ToDictionary(p=>p.Key,p=>p.Value),cooked=Game1.player.recipesCooked.Pairs.ToDictionary(p=>p.Key,p=>p.Value),
        fish_caught=Game1.player.fishCaught.Pairs.ToDictionary(p=>p.Key,p=>p.Value),minerals=Game1.player.mineralsFound.Pairs.ToDictionary(p=>p.Key,p=>p.Value),
        deepest_mine=Game1.player.deepestMineLevel,mail=Game1.player.mailReceived.ToArray(),
        quests=Game1.player.questLog.Select(q=>new{id=NativeQuestIdentity.Id(q),title=q.questTitle,description=q.questDescription,completed=q.completed.Value,recipient=SocialObservation.Recipient(q),recipient_display=SocialObservation.Recipient(q) is {} name?Game1.getCharacterFromName(name)?.displayName:null,social=SocialObservation.Quest(q)}).ToArray(),
        note="未覆盖全部成就条件；缺少条目不能解释为已完成"};
    private object ReadMap(JsonElement args) {
        string actorId=Text(args,"actor_id","player");var origin=mod.AgentMapOrigin(actorId);
        var l=origin.Location;int r=Math.Clamp(Number(args,"radius",8),1,20),cx=Number(args,"x",origin.Tile.X),cy=Number(args,"y",origin.Tile.Y);
        int width=l.Map.Layers[0].LayerWidth,height=l.Map.Layers[0].LayerHeight;
        cx=Math.Clamp(cx,0,width-1);cy=Math.Clamp(cy,0,height-1);var cells=new List<object>();var rows=new List<string>();
        int x0=Math.Max(0,cx-r),y0=Math.Max(0,cy-r);
        for(int y=y0;y<=Math.Min(height-1,cy+r);y++){var row=new System.Text.StringBuilder();for(int x=x0;x<=Math.Min(width-1,cx+r);x++) {
            var v=new Vector2(x,y);l.objects.TryGetValue(v,out var o);l.terrainFeatures.TryGetValue(v,out var feature);var dirt=feature as HoeDirt;
            string? action=l.doesTileHaveProperty(x,y,"Action","Buildings"),touch=l.doesTileHaveProperty(x,y,"TouchAction","Back");
            bool passable=PlayerExecutor.Passable(l,new(x,y)),water=l.isWaterTile(x,y);
            row.Append(water?'~':!passable?'#':l.doesTileHaveProperty(x,y,"Diggable","Back")!=null?'.':'_');
            if(o!=null||feature!=null||action!=null||touch!=null)cells.Add(new{x,y,
                item=o==null?null:ItemInfo(o),terrain=feature?.GetType().Name,watered=dirt?.state.Value==1,
                crop=dirt?.crop==null?null:new{harvest=dirt.crop.indexOfHarvest.Value,phase=dirt.crop.currentPhase.Value,dead=dirt.crop.dead.Value,ready=dirt.readyForHarvest()},action,touch});
        }rows.Add(row.ToString());}
        return new{actor_id=actorId,location=l.NameOrUniqueName,width,height,center=new[]{cx,cy},radius=r,x0,y0,
            exits=PlayerExecutor.Exits(l).Select(e=>new{e.X,e.Y,e.TargetName,e.TargetX,e.TargetY}),
            buildings=l.buildings.Select(b=>new{type=b.buildingType.Value,x=b.tileX.Value,y=b.tileY.Value,width=b.tilesWide.Value,height=b.tilesHigh.Value,door=b.humanDoor.Value.X<0?null:new{x=b.tileX.Value+b.humanDoor.Value.X,y=b.tileY.Value+b.humanDoor.Value.Y},interior=b.GetIndoors()?.NameOrUniqueName}),
            characters=l.characters.Select(n=>new{name=n.Name,x=n.TilePoint.X,y=n.TilePoint.Y,monster=n.IsMonster}),
            farm_animals=Game1.getFarm().getAllFarmAnimals().Where(a=>a.currentLocation==l).Select(a=>new{id=a.myID.Value,name=a.displayName,x=a.TilePoint.X,y=a.TilePoint.Y,pet=a.wasPet.Value,fullness=a.fullness.Value}),
            furniture=l.furniture.Select(f=>new{name=f.Name,x=f.TileLocation.X,y=f.TileLocation.Y}),
            home=Utility.getHomeOfFarmer(Game1.player).NameOrUniqueName,grid=rows,legend="# blocked, ~ water, . clear diggable, _ clear non-diggable; origin x0,y0; moving characters may block",cells=cells.Take(36),cells_truncated=cells.Count>36,note="建筑和出口先列出，cells截断时缩小radius或移动中心查询，缺省格子不等于没有对象"};
    }
}
