using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using MySql.Data.MySqlClient;

namespace TalesLand
{
	// =====================================================================
	// V123-Remove-Invalid-Functions (2026-12-05)
	//   v121: farm op100 只回 111（一次 UI handoff，修复"查看农场主"拉两次童话书），
	//         删 farmcard 开关。
	//   v122: farmjoinpopup / uinick 两实验键固化移除（进农场静默、昵称 both）。
	//   v123: charlist 实验键删除（农场门禁 v119 修好后无意义，不固化）：
	//         角色列表固定 BaseModelId + 201..205 角色物品，行为同原 all 值。
	//   friendopt.ini 活跃键剩余：farmlist / farmitems / farmdiag / sendlog。
	// =====================================================================
	/// <summary>
	/// TalesLand agent session. Speaks the opcode map in TlOpcodes.Generated.cs.
	/// Layouts copied from the traced emulator handlers, not from the 2026 server.
	/// </summary>
	public static class TlAgentHost
	{
		// ==================================================================
		// FROZEN v37 -- 农场三条 + 1970 三条，用户双开实测通过（2026-11-24）
		//
		// 实测证据（运行目录 Logs，会话 20261124_221309）：
		//   server settings 12 rows, farmperiod=0 periodSent=0
		//   farm created stamp for 3 = 1794727915000  (= 2026-11-15 15:31:55)
		//   farm period mode=created farm=3 a=1794727915000 b=1794727915000
		//   farm join req farm=3 ... self=1            <- +0x48 在过去也能进
		//   farm items replay 2 row(s) for farm 4
		//
		// 冻结的三条：
		//   1) 「农场已经制作成功」弹窗每次进农场都弹
		//      -> 根因（v119 最终结论）：ServerSetting 包的 op23 handler
		//         0x9541B2 格式 = U32 count + (STR key + STR value)×N，
		//         每条【没有】TYPE 字段。v37 加了 U32 TYPE 导致整包错位，
		//         CheckFarmPeirod 永远吃 default "1"；0x8053C6 的
		//         `cmp eax,1 / jne` 因此控制 MSG_CREATE_FARM_OK 弹出。
		//      -> 守卫：ServerSettings() 每条只能写 STR key + STR value，
		//         farmperiod 恒发 "0"。绝不加 TYPE（v37）也绝不加 TYPE=3
		//         （v118）—— 两次都被实测推翻，详见 FROZEN v119 注释。
		//   2) 【我的农场】显示的不是农场生成日期
		//      -> 根因：+0x48 被当成租期闸门填了未来值。
		//      -> 守卫：CheckFarmPeirod=0 时 0x8059CE 直接跳过 0x8059E4 那段
		//         64 位比较，所以 +0x48 可以填过去；旧做法是两个 u64 都填
		//         FarmCreatedOf()（生成日期优先取 userinfo.fdInsertTime）。
		//         ★ 这条已在下面被 v55 推翻，别照它改。
		//
		//      ★ v55 推翻上面这条守卫（2026-11-27 23:5x）：
		//        「CheckFarmPeirod=0 就跳过」在实机上是假前提。
		//        点「Myファームに入る」会弹 gui\farm\FarmTicketBuy.gui，
		//        而该 gui 全 exe 唯一引用点 0x804B49 在 0x804B10 内，
		//        0x804B10 的调用者只有 MyFarmJoin 的过期分支（0x805A08）
		//        和无农场分支（0x805B47）；过期分支又被
		//        `0x8059CE test ebx,ebx / je 0x805A55` 挡住，
		//        ebx = atoi(GetUserSystemInfo("CheckFarmPeirod","1"))。
		//        能弹窗 == 客户端读到的 CheckFarmPeirod != 0，
		//        即服务端下发的 0 客户端没吃到。
		//        -> 新守卫：WriteFarm 的两个 u64 都填期限（2099 unix ms），
		//           见 WriteFarm 处注释。
		//        ★ v116 推翻（2026-12-05 反汇编实证 + 用户双截图比对）：
		//          「两个槽都填期限」让【我的农场】的生成日期槽显示 2099。
		//          0x8059E4 的过期比较只读 +0x48（periodA），+0x50
		//          （periodB）是 0x804302 打印的生成日期槽，无任何比较
		//          引用。现在 periodA=2099 期限（闸门），periodB=
		//          FarmCreatedOf()（生成日期）。见 WriteFarm 处注释。
		//
		//      ★ v60 补充（2026-11-28 00:4x）—— 和上面两条都无关的一处真缺陷：
		//        tbluserfarm 里 userNum 1/2（v59 之前建的号）根本没有行，
		//        因为 v59 只在 CREATE_CHARACTER_REQ 里插。行不存在时
		//        FarmNameOf 只能回退昵称、MaxUsers 回 20、created 回今天。
		//        -> 守卫：LoadFarmStateFromDb 先 Database.BackfillFarms()
		//           按 userinfo 全表对齐（幂等），再读表。
		//           同时 FarmRowOf 必须填 OwnerNum=id，否则每次 SaveFarmState
		//           都会把 fdOwnerNum 覆盖回 0。
		//   3) 道具显示「使用期限已満了」/ 日期 1970年01月01日 09時00分
		//      -> 根因：DB 里 110 行真的过期了（旧默认 30 天租期），旧代码
		//         把负剩余钳到 1000ms，客户端立刻画过期；且 cardtime=zero
		//         让资料卡时间字段真的是 0。
		//      -> 守卫：StarterLeaseDays=36500、ItemDeadlineFromExpire 对
		//         expire<=0 和已过期都给永久、cardtime 默认 safe。
		//
		// ★ FROZEN v120 -- 回退开关全部移除：
		//   farmperiod 键（v99 删）/ itemlease 由 v45 缺省值固化；
		//   不要再给 ServerSettings 加 U32 TYPE（v37/v118 两次实践证明
		//   加了就整包错位、CheckFarmPeirod 吃默认 1）；也不要加别的
		//   字段 —— op23 只认 U32 count + (STR key + STR value)×N。
		// ==================================================================

		// ==================================================================
		// FROZEN v42 -- 聊天农场六条，用户双开实测通过（2026-11-25 22:20）
		//
		// 实测结论（用户原话）：
		//   1) 聊天农场开启后，列表能显示自己建的农场，名字也有
		//   2) 可以关闭聊天农场了
		//   3) 开/关的人数异常已解决（开 1/20，关 1/18）
		//   4) 开聊天农场后农场名会被保存
		//   5) 可以开启聊天农场了
		//   6) 农场主离场，聊天农场自动关闭
		//
		// 六条各自的根因与守卫点：
		//
		//   [1] 列表不显示 / 名字空白
		//       op16 那 0x90 字节的行，客户端 0x7F9EE0 只渲染三处：
		//         row+0x48 <- 0x9314C0 块里的字符串（农场名）
		//         row+0x24 <- farmMapImage_small%d 的图号
		//         row+0x40 <- talkType，1-based（0x7F9FC5 mov edi,[ebx+0x40] / dec edi）
		//       名字放线序第 3 项会落到 row+0x00，客户端永不渲染。
		//       守卫：FarmListRow() 里名字写进 0x9314C0 块（-> row+0x48），
		//             talkType 从 farmtalktype 取且必须 >= 1。
		//       另：op12 正文第一个 u32 恒 0（127 次轮询全是 00-00-00-00-0A-0X），
		//       不是 tab。守卫：HandleFarm 的 op12 段 `int listTab = 1;`。
		//
		//   [2] 关不掉聊天农场
		//       724 正文真实布局（客户端写包器 0x935D00）：
		//         U32 farmUnique | U8 talking | U8 type | U8 maxUsers | U8 tail | STR title
		//       第 5 字节才是 talking；第 6 字节在所有样本里恒 0x01。
		//       旧代码读反 -> talking 永远 1 -> 永远关不掉。
		//       守卫：HandleFarm 的 op724 与 HandleRoom 的 sub==724 两处都必须
		//             先 U32、再 talking、再 type、再 max、再 tail、再 String。
		//
		//   [3] 人数上限异常（1/1）
		//       顶栏数字在客户端 0x8EF380（另一份在 0x8F0630）：
		//         0x8EF40D  mov cl,[cache+0x171]        ; talking
		//         0x8EF421  movzx ecx, byte[cache+0x184] ; <== 开时的上限
		//         0x8EF42A  byte[farmMgr+0xA428] - 2     ; 关时的上限（20-2=18）
		//         0x8EF452  push 0xB54E64 = "<color=fefb1d>%d</color>/%d"
		//       而 cache+0x184 来自 725 的 farmInfo+0x04（0x5B4C50 拆包）。
		//       守卫：FarmTalkingModeBody 必须写 {talkType, maxUsers, talking}，
		//             第 2 个字节是人数上限，绝不能写 public。
		//       列表行同理：row+0x44 是上限（0x7FA0E4 movzx ecx, byte[ebx+0x44]），
		//       所以 FarmListRow 的 0x9314C0 块也要写 {type, max, talking}。
		//
		//   [4] 开完聊天农场名字被净空
		//       725 正文必须 6 段：U32 result / U8 talking / U8 type / U8 max /
		//       U8 x / STR name。少写 3 个字节时客户端会把字符串长度 dword
		//       当成 type 字节吃掉，然后读到一个错位的名字。
		//       守卫：FarmTalkingModeBody 的字段一个都不能删。
		//
		//   [5] 开不了聊天农场
		//       0x8EF417 要求 talkType != 0 才走 talking 分支，0 会被判成关闭。
		//       守卫：farmtalktype 默认 1，且 <1 时强制 1。
		//
		//   [6] 农场主离场，聊天农场不关
		//       服务端原来完全没做这件事（talking 只由 724 驱动）。
		//       守卫：CloseChatFarmOnLeave(roomId, userNum) 两个钩子
		//             -- LEAVE_ROOM_REQ（RoomId 清零前先抓 wasRoom）
		//             -- 断线路径（TakeSeat 之前先 RoomOf(gone) 反查）
		//             判定：房间 id >= 900053 且 farmUnique == 房间农场 id
		//                   且 farmUnique == 离场者账号（只认农场主）
		//             命中后置 talking=0，并给房里剩下的人推 725 + FarmInfo。
		//
		// 回退开关（只改 friendopt.ini，不用重编）：
		//   列表又空了   -> farmlistmode=1（强制 mode 1）
		//   行被丢弃     -> farmtalktype=1（必须 >= 1）
		//   地图图错     -> farmmaptype=0
		//   进房人数不对 -> farmroommax=auto（只影响进房容量，不影响顶栏上限）
		//
		// ★ 不要给 op12 加回 tab 回显：那个 u32 恒 0，回显就等于永远 mode 0。
		// ★ 不要把 724 的第 5 字节改回 public：第 6 字节恒 1，改回去就永远关不掉。
		// ★ 不要把 725 的 farmInfo+0x04 改回 public：顶栏会立刻变回 1/1。
		// ★ 关闭时顶栏显示 18 是客户端自己的 20-2（农场主 + ヘルパー 预留），
		//   全 exe 里 0xCBDFE8 没有任何写入，不由包驱动，改服务端无效。
		// ==================================================================

		// ==================================================================
		// FROZEN v44 -- 农场名称 / 公开状态 / 按昵称进农场，用户实测通过
		//                （2026-11-25 23:10）
		//
		// 用户验收的七条里，以下四条在这里冻结（聊天农场那三条在 FROZEN v42）：
		//
		// [1] 可以设置农场名称
		//     op720（走 513 房间信封，不是 333）-> op721：
		//       U32 result + U32 farmUnique + String name
		//     客户端 0x95D7B6 只在 result == 0 **且** farmUnique 等于自己的
		//     农场号时才采用新名字，所以两个字段必须原样回显。
		//     落盘：SetFarmNameOf -> farmstate.ini 的 id=name|public|talking|max|created
		//     回完 721 还要补一条 FarmInfo，否则 HUD / 大厅农场块还是旧名字。
		//     守卫：HandleRoom 的 sub == 720 分支；空名或 >20 字回 result 1。
		//
		// [2] 可以以玩家昵称 / 编号进农场
		//     op52 -> op53 / op54 -> op55：
		//       U32 result(0=找到) + U32 uniqueNum + U8 public
		//     **首个 result 字是必需的**：客户端 0x950ED1 先读 4 字节跟 0 比
		//     （0x950ED4）再读后两个字段；少了它客户端会把 uniqueNum 当错误码
		//     直接丢掉结果 —— 表现就是「回车没反应」。
		//
		// [3] 进农场后显示对方最后设置的农场名
		//     进农场 op0 里 `farmTitle = FarmNameOf(owner.Id, ownerNick)` 当房间
		//     标题。以前直接用昵称，改名后离开再进就变回昵称。
		//     实证：farmstate.ini 里 3=0002test / 4=0000test2 就是最后设的名字。
		//
		// [4] 农场不再默认上锁
		//     FarmPublicOf 查不到记录时 return true（默认公开）。
		//     op722 里 password 为空 -> public=1；非空 -> public=0。
		//
		// ★★★ 已知缺口，不要当成已修 ★★★
		//   农场密码本体**没有落盘，也没有校验**：
		//     - op722 只保存 public 标志，password 字符串读完就丢
		//       （日志里只有 pwlen=N，没有密码值）
		//     - farmstate.ini 的格式 id=name|public|talking|max|created 没有密码段
		//     - 进农场 op0 的 joinExtra（锁房对话框填的那个字）只打日志，不校验
		//   所以「农场密码可以保存为最后设置的」目前只是客户端 Farm_MakeRoom
		//   输入框的本地缓存：重启客户端就没了，而且设了密码的农场服务端并不
		//   拦人（任何人发 op0 都能进）。要做真，需要：密码写进 farmstate.ini、
		//   进农场时拿 joinExtra 比对、不符回 ENTER_ROOM_ACK result 63。
		// ==================================================================

		// ==================================================================
		// FROZEN v45 -- friendopt.ini 收缩：10 个键的【键】+【值】全部固化进源码，
		//               ini 里对应行已删除（2026-11-25 23:40）
		//
		// 目的：整理 friendopt.ini 时不可能再误删到这 10 项。它们的值现在
		// 就是代码里的字面量，改 ini 不再有任何影响。
		//
		// ★ 下面这 10 个键**已经从 friendopt.ini 删掉**，不要再往 ini 里加回来。
		//   在 ini 里写同名键是无效的，只会让人误以为还能调。
		//
		// ---- 农场期限 / 时区（这两个是真正硬编码，FriendOpt 调用已移除）----
		//   farmdays  = 0     永久。见 FarmDays()
		//   tzoffset  = 0     不偏移。见 TzOffsetMs()
		//
		// ---- 以下 8 个是「默认参数即固化值」，FriendOpt 调用保留但 ini 行已删 ----
		//   删掉 ini 行后走的就是代码默认参数，值与原先的 ini 完全一致，
		//   行为零变化，只是失去了热切换能力（这是本次的目的）。
		//
		//   cardtime     = "safe"     L6794  资料卡时间填真实值、哨兵用 0
		//                                     （full 会让客户端闪退：ulong.MaxValue
		//                                      被格式化成公元 6 万年）
		//   itemlease    = "keep"     L6277  已过期道具当永久，不盖「使用期限已満了」
		//   farmu64      = 已固化  WriteFarm 两个 u64 都填期限（2099 unix ms）
		//                              +0x50 不再是生成日期 —— 实机证明分开填
		//                              会被判过期，见 WriteFarm 处注释
		//   farmperiod   = "0"        L6468  下发 CheckFarmPeirod=0
		//                                     （=1 会每次进农场弹「农场制作成功」）
		//   farmlistmode = "-1"       L5818  op16 header 自动选模式（必须 mode 1）
		//   farmtalktype = "1"        L5894/L6002  聊天农场类型字节
		//   farmmaptype  = "0"        L5900  农场地图类型
		//   farmroommax  = "auto"     L6122  房间人数上限自动（农场容量 20）
		//
		// ★ 反过来：下面这些键**仍然在 friendopt.ini 里**，仍然是热切换，
		//   不要误以为也固化了 ——
		//   farmlist / farmitems / sendlog / farmdiag
		//   （好友七键 v115、farmperiod v120、farmcard v121、
		//     farmjoinpopup + uinick v122、charlist 实验键已删除，不在热切换列表）
		//
		// ------------------------------------------------------------------
		// FROZEN v108 -- 农场五键彻底固化，FriendOpt 调用已【全部移除】
		//               （2026-12-05 02:00 复原 00:04 状态）
		//
		// 编号说明：不叫 v102，是因为 v100~v107 已被好友列表那批实验占用
		// （完整快照见 TalesLand/TlAgent.cs.v107_friend_work），避免混淆。
		//
		// 与 v45 的区别：v45 只是删了 ini 行、保留 FriendOpt 默认参数；
		// v102 是连调用一起删掉，值变成代码里的 const / 字面量。
		// 这样即使有人在 ini 里手写这些键，也【绝对不会】被读到。
		//
		//   farmperiod   = "0"  ServerSettings() 内 const CheckFarmPeriodValue
		//        CheckFarmPeirod 恒写 0（无条件覆盖 + 缺失补行），农场合久、
		//        不弹「农场制作成功」、不触发 FarmTicketBuy.gui 死路径。
		//        删掉的 1 / keep 两个值：1 会重新打开过期判定；keep 依赖 DB 里
		//        本来就不存在的那一行，等于没写。v120 又删掉 inject/hasPeriod
		//        的死分支 —— 固化值不再有任何条件包裹。
		//
		//   farmroommax  = auto = FarmMaxOf(farm)   进房 HUD 打包处
		//        删掉 +N / -N / 绝对值三条分支。客户端自己会做 +2 换算，
		//        服务端再补一次会被钳到 20 以下。
		//
		//   farmtalktype = 1    FarmListRow() + FarmTalkingModeBody()
		//        两处都恒 1。写 <1 会被客户端判成非法类型 ——
		//        名字控件空白 + 人数显示 "[0/0]"。
		//
		//   farmmaptype  = 0    FarmListRow()
		//        非 0 会去加载不存在的 farmMapImage_small%d.png。
		//
		//   farmlistmode = 回显 tab        FarmListMode()
		//        整个函数简化成 return (tab<0||tab>3) ? 1 : tab;
		//        mode 与 tab 不符时客户端一行都不画。
		//
		//   farmlistab   = A=count / B=0   FarmListHeader()
		//        删掉整段 "a,b" 解析。A=总行数、B=页码，这就是正确值。
		//
		// 另：grouplist 的【默认值】按 FROZEN v101 从 "6" 改为 "both"
		//     （键本身仍可热切换，见 sub10/sub13 handler 处的注释）。
		//
		// FROZEN v96 -- farmticket 键与 GET_MY_TICKET_INFO(270/271) handler 已彻底删除。
		//   用户实测：客户端「我的票券」只读本地 GUI，根本不解析服务端 271 的票券数，
		//   服务端回什么数字都无效。op270 现在落到 unhandled opcode 日志分支
		//   （只记日志，不断线、不响应），对客户端零影响。
		//   枚举 GET_MY_TICKET_INFO_REQ/ACK 保留（opcode 名称表 Name() 要用）。
		// ==================================================================
		//
		// FROZEN v109 -- 接力赛（リレー）模式基础修复（2026-12-05 实测通过）
		//
		// 两个修复，都是「服务端以前根本没处理、客户端点了没反应」的问题，
		// 已从正确客户端 trgame.exe 逆向确认（VA = 0x400000 + 文件偏移）：
		//
		// 1) sub 552 / 555 handler（HandleRoom）
		//    客户端点 TeamA~F / 棒次 / 左右 Wait 发 sub 552（body 1 字节选码），
		//    点「Team 自動選択」(AutoTeamSelectBtn) 发 sub 555（无 body）。
		//    以前这两个 opcode 落到 handler 末尾的未处理分支，请求全丢。
		//    现已实现：回 553 = ROOM_PLAYER_SELECT_RELAY_TEAM {U8 index, U8 value}
		//    并广播全房。选码表（逆向 send552 函数 0x922410 的 21 处调用点）：
		//      1/2 = 左/右 wait_btn；3..20 = 6 队 × 3 棒次
		//      TeamA 3,4,5 / B 6,7,8 / C 9,10,11 / D 12,13,14 / E 15,16,17 / F 18,19,20
		//    ★ 只有 3..20 才写 Seat.Team；1/2 是 Wait，绝不能当队伍统计。
		//
		// 2) sub 575 开始条件（HandleRoom）
		//    接力赛房间（room.Tread）要求【至少 2 个队伍各满 3 人】才准开始，
		//    否则回 REUQEST_CANT_START_COUNTING_ACK。
		//    以前只检查房主，实测 2 人在不同队就能开局（违反接力赛规则）。
		//    人数按 Seat.Team 分组统计（1..6 = A..F）。
		//
		// 已知边界：Seat 没有独立棒次字段，棒次只体现在发给客户端的 value 上；
		//   真正的接力跑动（交接区、棒次顺序）还要处理
		//   RELAY_PREPARE_NEXT_RUNNER(1831/1842) 与 BATON_INPUT(446/519)，尚未实现。
		// 房间队伍状态在内存里，重启服务端会清空，需要重新组队。
		// ==================================================================

		private const int Seed = 0x5eed1234;
		private const int FarmMapType = 1;
		private const int FarmMaxPlayers = 20;
		private const int ParkKind = 47;
		private const int ParkMaxPlayers = 30;
		private const int ParkMap = 33;
		private const int ParkRoomId = 1;

		// ---- 334 (FARM_ENVELOPE_ACK) sub-command numbers, recovered from the
		// client's own dispatch:  eax = sub - 3;  idx = byte[0x953054 + eax];
		// target = dword[0x952F40 + idx*4].  Only these are actually handled:
		//   16 -> 0x94FDED   chat-farm list rows
		//   18 -> 0x950A71   "my farm"  =  U32 result + Farm struct + U8 flag
		// Sub 17 lands on the default case, i.e. the client NEVER asks for 18 --
		// the server has to push it. This one packet is what fills the client's
		// global myFarm block at 0xCB0DC0 + 0xA8D8; without it farmUniqueNum
		// stays 0, gui\lobby\farm_pierofarmdlg.gui prints MSG_NO_KEEP_FARM and
		// its join button falls through to the "buy a farm point" branch, which
		// loads gui\farm\FarmTicketBuy.gui -- a file that does not exist in ANY
		// package of this client build (tr1/tr2/tr3/material/scripts all
		// enumerated). That is the "Cannot open file!" crash on the park clown
		// and on the farm-list "enter farm" button.
		// The farm struct is pushed as sub 24 (FARM_GET_MY_FARM_INFO_OK), never
		// as sub 18: sub 18 only carries the "your farm changed" flag (+0x5F8)
		// and does NOT refresh the client's myFarm copy, so the farm window
		// keeps a zero farmUnique and its join button loads FarmTicketBuy.gui.

		// Farm rental period. The client stores two timestamps in the farm
		// struct (+0x48 and +0x50) and formats the second one as
		// "%d%s %d%s %d%s" with ITEM_TIME_YEAR/MONTH/DAY at 0x8042E1.
		// Never-expiring rental. The client formats +0x50 with ITEM_TIME_YEAR /
		// MONTH / DAY (0x804302) and hides the "renew" branch while it is in the
		// future, so a far date is what makes every player look like they hold a
		// permanent farm ticket. 2035 used to be enough; 2099 removes any doubt
		// and still fits a FILETIME comfortably.
		private static readonly ulong FarmPeriodEnd =
			(ulong)new DateTime(2099, 12, 31, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

		// v31: the rental deadline is now "now + N days" (default 30) and it is
		// expressed in UNIX MILLISECONDS, not FILETIME.
		//
		// Proof for the unit (client 0x805720 MyFarmJoin):
		//   008059B3  call 0x639170
		//   008059BA  call 0x639250          ; returns 64-bit "now" in EDX:EAX
		//   008059BF  mov ebp, eax           ; now low
		//   008059C1  mov [esp+0x14], edx    ; now high
		//   008059E4  mov ecx, [esi+0xA920]  ; farm +0x48 low
		//   008059EA  mov eax, [esi+0xA924]  ; farm +0x48 high
		//   008059F4  sub ecx, ebp
		//   008059F6  sbb eax, ebx
		//   008059F8  test eax,eax
		//   008059FA  jg  0x805A55           ; deadline - now > 0 -> OK
		//   008059FC  jl  0x805A02           ; < 0 -> MSG_FARM_EXPIRED_PERIOD
		// and inside 0x639250:
		//   call [0xaf0254]                  ; GetSystemTimeAsFileTime(&ft)
		//   sub  ft, [0xC1C328]              ; 0x019DB1DED53E8000
		//   call 0x9FCA80(ft, 10000)         ; /10000  -> milliseconds
		// 0x019DB1DED53E8000 == 116444736000000000 == the unix epoch as FILETIME,
		// so the subtraction yields **unix milliseconds**. Same unit the profile
		// card wants: a 0 there renders as 1970-01-01 09:00 JST, which is exactly
		// unix 0 in a UTC+9 client.
		//
		// Why not 2099 / ulong.MaxValue: the client feeds these values straight
		// into its date formatter. A value near 0xFFFFFFFFFFFFFFFF came out as
		// year ~60000 and killed the profile card (v22/v24 crash). now+30d is a
		// plain near-future timestamp and survives formatting.
		//
		// The retail game never sold a "farm ticket": a farm was permanent once
		// created. Every "period expired / buy a farm ticket" popup in this build
		// is therefore a side effect of the number we put in the struct, not of
		// any real rental rule.
		//
		// FROZEN v45 -- farmdays 已固化进源码，friendopt.ini 里的 farmdays 键
		//               已删除（2026-11-25 23:40）。
		//
		// 固化值 = 0（永久）。农场窗口的「到期日」位置显示的是农场生成日期，
		// 生成日期记在 farmstate.ini 第 5 段，第一次见到该农场时写入，之后永不变。
		//
		// ★ 不要再把这个值做成可配置。非 0 就是「滚动租期 now + N 天」，
		//   那正是「每次重登农场窗口日期都变」的原因。原版从 2007/2008 上线起
		//   就没有「农场使用券」，农场建好即永久。
		//
		// 要恢复热切换：把下面那行 return 0 换回
		//   int.TryParse(FriendOpt("farmdays", "0").Trim(), out parsed)
		//   && parsed >= 0 && parsed <= 3650 ? parsed : 0
		private static int FarmDays()
		{
			return 0;
		}

		// 2099-12-31 00:00 UTC as unix milliseconds. Comfortably in the future for
		// every comparison the client makes, and small enough that it is still a
		// sane signed 64-bit value.
		private const ulong FarmPermanentUnixMs = 4102358400000UL;

		/// <summary>
		/// Farm rental deadline in unix milliseconds - the unit client 0x805720
		/// (MyFarmJoin) compares against its own 64-bit clock. This is what
		/// myFarm+0x48 (manager+0xA920) must hold.
		/// </summary>
		private static ulong FarmDeadlineUnixMs()
		{
			int days = FarmDays();
			if (days <= 0)
			{
				return FarmPermanentUnixMs;
			}
			return (ulong)(DateTime.UtcNow.AddDays(days) - UnixEpoch).TotalMilliseconds;
		}

		private static readonly DateTime UnixEpoch =
			new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// false = never answer the chat farm list poll (12/15). The client keeps the
		// rows it registered itself from the 725 success path. See HandleFarm.
		private const bool ReplyEmptyFarmList = false;
		private const int RelayPort = 9503;
		private const int DefaultRaceMap = 1;
		private const int GameKindFarm = 53;

		// FROZEN v97 -- v32 的 TalesBook / 农场收藏图鉴(423->424)实验代码已全部删除。
		//   童话书 BUG 在 v54 已用 BookUnlockFlag/BookQuestNum 固化；
		//   「查看农场主是谁」v121 起只回 111（一次 UI handoff，见 FROZEN v121）；
		//   与 423 收藏图鉴无关（op423 客户端默认 stub，不期待回应）。
		//   op423 现在落到 unhandled opcode 日志分支（只记日志，不断线、不响应）。
		//   枚举 MY_FARM_COLLECTION_LIST_REQ/OK(423/424) 保留供 Name() 日志使用。
		private const int MakeRoomFailAlready = 2;
		private const int MakeRoomFailOther = 7;
		private const int EnterRoomFailed = 63;
		private const int EnterRoomMissing = 1;
		private const int EnterRoomFull = 4;
		private const int EnterRoomPassword = 7;
		private const int LicenseStartFailed = 84;
		private const int HellEntryLicense = 1;
		// Lease applied when an item description carries no fdLeaseDays of its
		// own. It used to be 30, which silently expired every "permanent" grant
		// after a month (that is where the 110 dead rows in tblavataruser came
		// from). 100 years = permanent in practice.
		// FROZEN v37 -- 不要改回 30，改回去会重新产生大批过期道具。
		private const int StarterLeaseDays = 36500;

		private static readonly object SendLock = new object();
		private static readonly List<Live> Lives = new List<Live>();
		private static readonly Dictionary<int, string> Online = new Dictionary<int, string>();
		private static readonly HashSet<int> InRoom = new HashSet<int>();
		private static readonly HashSet<int> InPark = new HashSet<int>();
		private static readonly object RoomsLock = new object();
		private static readonly Dictionary<int, GameRoom> Rooms = new Dictionary<int, GameRoom>();
		private static TlDb Database;

		private sealed class Live
		{
			public NetworkStream Stream;
			public TlLink Link;
			public int UserNum;
			public string Name;
			public Session Session;
		}

		private sealed class Seat
		{
			public int UserNum;
			public int Index;
			public string Name;
			public byte[] Card;
			// 1..6 = 队伍 A..F；0 = 还没选队（接力赛的左右 Wait / 未点队）。
			public int Team;
			// ★ v127：Team 只有 0 时无法区分「选了左/右 Wait」和「从没点过队」，
			//   而接力赛门禁必须知道谁"没入队伍"。sub552 只要收到 1..20 任一选码就置真。
			public bool TeamPicked;
			public bool Ready;
			// ★ v148：接力赛里客户端**不上报** Ready（实测 FF-20-02 为 0 条），
			//   Seat.Ready 恒为 false，不能拿它当门禁。只有当真收到过一次
			//   「取消准备」(Ready=0) 时才置真，用于拦截"主动取消"这种情况。
			public bool ReadyDenied;
			// ★ v151：棒次（1..3）。选码 3..20 拆成 team + leg：
			//   team = (sel-3)/3 + 1，leg = (sel-3)%3 + 1。
			//   接力赛换棒必须知道"谁是下一棒"，否则跑者跑完三圈
			//   还是同一个人（实测 LAP 1/3→2/3→3/3 全是 index 0）。
			public int RelayLeg;
		}

		private sealed class GameRoom
		{
			public int Id;
			public int Kind;
			public int Max;
			public string Title;
			public string Password;
			public bool Team;
			public bool Tread;
			public bool Item;
			public int Map;
			public int Master;
			// ★ v127：接力赛门禁需要判断"游戏房人数是否已经达到队伍需求"。
			//   客户端建房时只给了 max，没给"每队几人"。这里在接力赛房间里
			//   记录一次观察到的最大应到人数（见 RelayExpectedOf），
			//   一旦有队伍凑满就锁定，避免玩家陆续进出时反复改变口径。
			public int RelayExpected;
			public bool Loading;
			public bool ResultSent;
			public bool ReturnArmed;
			public Timer GoalWindow;
			// The 8 second "leave the result board" timer has to be reachable from
			// the room, otherwise the GC is free to collect it before it fires and
			// the MOVE_TO_GAME_ROOM is never sent -- the client then sits on the
			// result board forever.  That is the intermittent "stuck at the result
			// screen" report: the same build returns in 8s or hangs depending on
			// when a collection happens to run.
			public Timer ReturnTimer;
			public readonly HashSet<int> Loaded = new HashSet<int>();
			public readonly List<GoalMark> Goals = new List<GoalMark>();
			public readonly List<Seat> Seats = new List<Seat>();
		}

		private sealed class GoalMark
		{
			public int UserNum;
			public int Index;
			public uint Milliseconds;
		}

		private sealed class RoomNote
		{
			public NetworkStream Stream;
			public TlLink Link;
			public byte[] Payload;
		}

		public sealed class OnlineUser
		{
			public int UserNum { get; set; }
			public string Name { get; set; }
		}

		private static readonly int[] EmptyU32Lists = new int[]
		{
			(int)TlAgentPacket.CHAOS_CHANNEL_GET_ALL_USER_POINT_INFO_REQ, (int)TlAgentPacket.CHAOS_CHANNEL_GET_ALL_USER_POINT_INFO_OK,
			(int)TlAgentPacket.GET_QUEST_STATE_EX_REQ, (int)TlAgentPacket.GET_QUEST_STATE_EX_OK,
			(int)TlAgentPacket.CHALLENGE_SUBJECT_INFO_REQ, (int)TlAgentPacket.CHALLENGE_SUBJECT_INFO_ACK,
			(int)TlAgentPacket.UNK_427, (int)TlAgentPacket.UNK_428,
			(int)TlAgentPacket.UNK_429, (int)TlAgentPacket.UNK_430,
			(int)TlAgentPacket.EMBLEM_USER_INFO_REQ, (int)TlAgentPacket.EMBLEM_USER_INFO_RESULT_OK,
			(int)TlAgentPacket.EMBLEM_MISSION_USER_INFO_REQ, (int)TlAgentPacket.EMBLEM_MISSION_USER_INFO_RESULT_OK
		};

		private static readonly int[] ResultThenEmpty = new int[]
		{
			(int)TlAgentPacket.GET_ITEMMSG_REQ, (int)TlAgentPacket.GET_ITEMMSG_ACK,
			(int)TlAgentPacket.EXTRA_ABILITIES_REQ, (int)TlAgentPacket.EXTRA_ABILITIES_FAILED,
			(int)TlAgentPacket.QUEST_GET_ALL_STATE_REQ, (int)TlAgentPacket.QUEST_GET_ALL_STATE_ACK
		};

		public static void Start(string host, int port, string connectionString)
		{
			TlDb db = new TlDb(connectionString);
			Database = db;
			// v53 -- 启动时就建表 + 做一次性 ini 迁移，别等第一个玩家登录才做。
			// 放在这里的好处：出问题启动日志里立刻能看到，而不是等玩家报「书不亮」。
			EnsureQuestState();
			// v58 -- 农场同样启动即建表 + 迁移，日志里直接能看到
			// 「farm state: db rows=N」还是「migrated to tbluserfarm: N farm(s)」。
			EnsureFarmState();
			// v59 -- 农场佈置物件表（tbluserfarmitem）同理，启动即建表 + 迁移。
			EnsureFarmItems();
			IPAddress ip = IPAddress.Parse(host);
			AdvertisedHost = host;
			TlCommunityHost.Start();
			TlListen.Serve("TalesLand-Agent", ip, port, delegate(NetworkStream stream, string remote)
			{
				Run(stream, remote, db);
			});
		}

		private static string AdvertisedHost = "127.0.0.1";

		private sealed class Session
		{
			public int? AccountId;
			public int? CharacterSetNum;
			public int? PlayedModel;
			public bool SeedConsumed;
			public ulong ClockAnchor;
			public DateTime ClockAtUtc;
			public int? GameIndex;
			public int RoomId;
			public int MiniMap;
			public readonly Dictionary<int, int> MiniScores = new Dictionary<int, int>();
			public int CapsuleItem;
			public int CapsuleMachine;
			public int LicenseType;
			public int LicenseMission;
			public int TimeAttackMap;
			public byte[] PendingSuit;
			public byte[] UdpBlock;
			// FROZEN v50 -- 本条连接（= 一次登录）是否已经发过童话书解锁奖励。
			// 门禁位是客户端进程内存里的东西，进程一退就清零，所以必须每次
			// 登录重新发一次；用 Session 字段做粒度，而不是按账号落盘。
			public bool BookRewardSent;
			// v135: 原来的 QuestStateRestoredFor 已删除。它属于「343 时逐条补登
			// 任务状态」这套机制，而该机制已整体移除（362 行宽修正后不再需要）。
		}

		private static void Run(NetworkStream stream, string remote, TlDb db)
		{
			TlLink link = new TlLink();
			Session session = new Session();
			Live live = new Live { Stream = stream, Link = link, Session = session };
			lock (SendLock)
			{
				Lives.Add(live);
			}
			byte[] buf = new byte[8192];
			TlLog.Info("connected");
			try
			{
			while (true)
			{
				int n = stream.Read(buf, 0, buf.Length);
				if (n <= 0)
				{
					return;
				}
				byte[] chunk = new byte[n];
				Buffer.BlockCopy(buf, 0, chunk, 0, n);
				string fatal;
				List<byte[]> payloads = link.Receive(chunk, out fatal);
				if (fatal != null)
				{
					TlLog.Warn("agent framing " + fatal);
					return;
				}
				foreach (byte[] payload in payloads)
				{
					int op;
					int size;
					if (!TlOpcode.TryRead(payload, 0, out op, out size))
					{
						continue;
					}
					TlReader reader = new TlReader(payload, size);
					Handle(stream, link, db, session, remote, op, reader);
				}
			}
			}
			finally
			{
				int gone = 0;
				lock (SendLock)
				{
					Lives.Remove(live);
					if (live.UserNum > 0)
					{
						bool replaced = false;
						foreach (Live other in Lives)
						{
							if (other.UserNum == live.UserNum)
							{
								replaced = true;
								break;
							}
						}
						if (!replaced)
						{
							Online.Remove(live.UserNum);
							InRoom.Remove(live.UserNum);
							InPark.Remove(live.UserNum);
							gone = live.UserNum;
						}
					}
				}
				if (gone > 0)
				{
					// Resolve the room first: TakeSeat() deletes the seat, and a farm
					// owner dropping the socket has to close their talking farm too.
					int goneRoom = RoomOf(gone);
					SendRoomNotes(TakeSeat(gone));
					CloseChatFarmOnLeave(goneRoom, gone);
					// v110 -- 断线即向所有加我为好友的人广播 status=0（灰）。
					BroadcastPresence(gone, live.Name, false);
				}
			}
		}

		public static string OnlineSummary()
		{
			lock (SendLock)
			{
				int users = Online.Count;
				string names = "";
				if (users > 0)
				{
					names = " " + string.Join(", ", new List<string>(Online.Values).ToArray());
				}
				return "ShowInfo - user(" + users + "), room(" + InRoom.Count + "), parkroom(" + InPark.Count + ")" + names;
			}
		}

		public static void ReloadServerSettings()
		{
			if (Database == null)
			{
				throw new InvalidOperationException("Agent is not started");
			}
			Database.ReloadSettings();
			byte[] payload = ServerSettings(Database);
			Live[] copy;
			lock (SendLock)
			{
				copy = Lives.ToArray();
			}
			foreach (Live live in copy)
			{
				try
				{
					Send(live.Stream, live.Link, payload);
				}
				catch (Exception ex)
				{
					TlLog.Warn("settings push failed: " + ex.Message);
				}
			}
			TlLog.Info("reloaded tblServerSettingInfo " + Database.ClientSettings.Count);
		}

		public static int ReloadMaps()
		{
			if (Database == null)
			{
				throw new InvalidOperationException("Agent is not started");
			}
			int maps = Database.CountMaps();
			TlLog.Info("reloaded tblmapinfo " + maps);
			return maps;
		}

		public static List<OnlineUser> OnlineUsers()
		{
			List<OnlineUser> list = new List<OnlineUser>();
			lock (SendLock)
			{
				foreach (Live live in Lives)
				{
					if (live.UserNum <= 0)
					{
						continue;
					}
					list.Add(new OnlineUser
					{
						UserNum = live.UserNum,
						Name = string.IsNullOrEmpty(live.Name) ? ("user " + live.UserNum) : live.Name
					});
				}
			}
			return list;
		}

		public static bool DisconnectUser(int userNum)
		{
			List<NetworkStream> streams = new List<NetworkStream>();
			lock (SendLock)
			{
				for (int i = Lives.Count - 1; i >= 0; i--)
				{
					if (Lives[i].UserNum != userNum)
					{
						continue;
					}
					streams.Add(Lives[i].Stream);
					Lives.RemoveAt(i);
				}
				if (streams.Count > 0)
				{
					Online.Remove(userNum);
					InRoom.Remove(userNum);
					InPark.Remove(userNum);
				}
			}
			foreach (NetworkStream stream in streams)
			{
				try
				{
					stream.Close();
				}
				catch (Exception)
				{
				}
			}
			return streams.Count > 0;
		}

		private static void MarkOnline(Session session, NetworkStream stream, int userNum, string name)
		{
			if (userNum <= 0)
			{
				return;
			}
			session.AccountId = userNum;
			string shown = string.IsNullOrEmpty(name) ? ("user " + userNum) : name;
			lock (SendLock)
			{
				Online[userNum] = shown;
				foreach (Live live in Lives)
				{
					if (live.Stream == stream)
					{
						live.UserNum = userNum;
						live.Name = shown;
						break;
					}
				}
			}
			// v110 -- 登录即向所有加我为好友的人广播 status=1（绿）。
			BroadcastPresence(userNum, shown, true);
		}

		private static void SendRoomNotes(List<RoomNote> notes)
		{
			if (notes == null)
			{
				return;
			}
			foreach (RoomNote note in notes)
			{
				try
				{
					Send(note.Stream, note.Link, note.Payload);
				}
				catch (Exception ex)
				{
					TlLog.Warn("room notify failed: " + ex.Message);
				}
			}
		}

		private static List<RoomNote> NotesFor(List<int> users, byte[] payload)
		{
			List<RoomNote> notes = new List<RoomNote>();
			if (payload == null || users == null || users.Count == 0)
			{
				return notes;
			}
			lock (SendLock)
			{
				foreach (Live live in Lives)
				{
					if (live.Stream == null || live.Link == null || !users.Contains(live.UserNum))
					{
						continue;
					}
					notes.Add(new RoomNote { Stream = live.Stream, Link = live.Link, Payload = payload });
				}
			}
			return notes;
		}

		private static void ClearSeatSession(int userNum)
		{
			lock (SendLock)
			{
				foreach (Live live in Lives)
				{
					if (live.UserNum == userNum && live.Session != null)
					{
						live.Session.GameIndex = null;
						live.Session.RoomId = 0;
					}
				}
			}
		}

		private static bool Seated(int userNum)
		{
			foreach (GameRoom room in Rooms.Values)
			{
				foreach (Seat seat in room.Seats)
				{
					if (seat.UserNum == userNum)
					{
						return true;
					}
				}
			}
			return false;
		}

		private static bool HasIndex(GameRoom room, int index)
		{
			foreach (Seat seat in room.Seats)
			{
				if (seat.Index == index)
				{
					return true;
				}
			}
			return false;
		}

		private static bool RoomMatches(GameRoom room, int battle, int tread, int item)
		{
			if (battle == 0 && !room.Team)
			{
				return false;
			}
			if (battle == 1 && room.Team)
			{
				return false;
			}
			if (tread == 0 && !room.Tread)
			{
				return false;
			}
			if (tread == 1 && room.Tread)
			{
				return false;
			}
			if (item == 0 && !room.Item)
			{
				return false;
			}
			if (item == 1 && room.Item)
			{
				return false;
			}
			return true;
		}

		// ------------------------------------------------------------------
		// Team bookkeeping.
		//
		// The client never invents a team for itself: it only sends 549 (its own
		// pick) and then waits for the 550 echo before it draws the team column.
		// A room therefore started with every seat on team 0, which is why a
		// freshly created team room showed no colour at all and the result board
		// had no team to group its rows by.  The server now assigns a team the
		// moment a seat is created and echoes 550 to the whole room.
		//
		// Seats are stored 1-based (1 = red, 2 = blue) because that is exactly
		// what 549 carries on the wire.  The result packet uses a different
		// encoding and is dealt with inside GameResult.
		// ------------------------------------------------------------------
		private static int PickTeam(GameRoom room)
		{
			if (!room.Team)
			{
				return 0;
			}
			int one = 0;
			int two = 0;
			foreach (Seat seat in room.Seats)
			{
				if (seat.Team == 1)
				{
					one++;
				}
				else if (seat.Team == 2)
				{
					two++;
				}
			}
			if (one == 0 && two == 0)
			{
				return 1;
			}
			return one <= two ? 1 : 2;
		}

		private static byte[] TeamNote(int index, int team)
		{
			return new TlWriter((int)TlAgentPacket.ROOM_PLAYER_SELECT_TEAM).U8(index).U8(team).Payload();
		}

		/// <summary>
		/// A team battle with every seat on the same team is a degenerate match:
		/// the board has one group, the podium has nothing to compare and the
		/// result rows land in a team nobody is scored against.  The client lets
		/// the master start it anyway, so the server re-splits the seats by index
		/// at start time and echoes the new teams.  Only the all-one-team case is
		/// touched -- an intentional 2v1 is left alone.
		/// </summary>
		private static List<RoomNote> BalanceTeams(int roomId)
		{
			List<int> users = new List<int>();
			List<byte[]> notes = new List<byte[]>();
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room) || !room.Team || room.Seats.Count < 2)
				{
					return new List<RoomNote>();
				}
				bool anyOne = false;
				bool anyTwo = false;
				foreach (Seat seat in room.Seats)
				{
					if (seat.Team == 1)
					{
						anyOne = true;
					}
					else if (seat.Team == 2)
					{
						anyTwo = true;
					}
				}
				if (anyOne && anyTwo)
				{
					return new List<RoomNote>();
				}
				List<Seat> sorted = new List<Seat>(room.Seats);
				sorted.Sort(delegate(Seat a, Seat b) { return a.Index.CompareTo(b.Index); });
				int team = 1;
				foreach (Seat seat in sorted)
				{
					seat.Team = team;
					notes.Add(TeamNote(seat.Index, team));
					team = team == 1 ? 2 : 1;
				}
				foreach (Seat seat in room.Seats)
				{
					users.Add(seat.UserNum);
				}
			}
			List<RoomNote> result = new List<RoomNote>();
			foreach (byte[] note in notes)
			{
				result.AddRange(NotesFor(users, note));
			}
			TlLog.Info("room teams rebalanced " + roomId + " -> " + notes.Count + " seats");
			return result;
		}

		private static byte[] EnterRoomFail(int reason, bool extra)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.ENTER_ROOM_ACK).U32(EnterRoomFailed).U8(reason);
			if (extra)
			{
				w.U8(0);
			}
			return w.Payload();
		}

		private static List<RoomNote> TakeSeat(int userNum)
		{
			int index = -1;
			int master = -1;
			int roomId = 0;
			List<int> others = new List<int>();
			lock (RoomsLock)
			{
				GameRoom found = null;
				Seat seat = null;
				foreach (GameRoom room in Rooms.Values)
				{
					foreach (Seat one in room.Seats)
					{
						if (one.UserNum == userNum)
						{
							found = room;
							seat = one;
							break;
						}
					}
					if (found != null)
					{
						break;
					}
				}
				if (found == null)
				{
					return new List<RoomNote>();
				}
				index = seat.Index;
				found.Seats.Remove(seat);
				foreach (Seat one in found.Seats)
				{
					others.Add(one.UserNum);
				}
				if (found.Seats.Count == 0)
				{
					Rooms.Remove(found.Id);
				}
				else
				{
					roomId = found.Id;
				}
				if (roomId != 0 && index == found.Master)
				{
					int next = int.MaxValue;
					foreach (Seat one in found.Seats)
					{
						if (one.Index < next)
						{
							next = one.Index;
						}
					}
					found.Master = next;
					master = next;
				}
			}
			ClearSeatSession(userNum);
			List<RoomNote> notes = NotesFor(others, new TlWriter((int)TlAgentPacket.WAIT_PLAYER_OUT).U8(index).Payload());
			if (master >= 0)
			{
				notes.AddRange(NotesFor(others, new TlWriter((int)TlAgentPacket.SET_MASTER).U8(master).Payload()));
				TlLog.Info("room master moved to " + master);
			}
			if (roomId != 0)
			{
				notes.AddRange(FinishLoadNotes(roomId));
				notes.AddRange(FinishRaceNotes(roomId));
			}
			return notes;
		}

		private static List<RoomNote> FinishLoadNotes(int roomId)
		{
			List<int> users = new List<int>();
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room) || !room.Loading || room.Seats.Count == 0)
				{
					return new List<RoomNote>();
				}
				foreach (Seat seat in room.Seats)
				{
					if (!room.Loaded.Contains(seat.UserNum))
					{
						return new List<RoomNote>();
					}
					users.Add(seat.UserNum);
				}
				room.Loading = false;
				room.Loaded.Clear();
			}
			// CGameClock is cleared to 0 by the loading-end packet and then counts frames at 60Hz.
			// A wall-clock tick leaves the start gate waiting for that many frames.
			const uint startFrame = 90;
			List<RoomNote> notes = NotesFor(users, new TlWriter((int)TlAgentPacket.ALL_USER_END_LOADING).Payload());
			notes.AddRange(NotesFor(users, new TlWriter((int)TlAgentPacket.START_GAME_RES).U32(startFrame).U32(0).Payload()));
			TlLog.Info("room load done start frame " + startFrame);
			return notes;
		}

		private static List<RoomNote> FinishRaceNotes(int roomId)
		{
			List<int> users = new List<int>();
			List<GoalMark> goals = new List<GoalMark>();
			List<Seat> seats = new List<Seat>();
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room) || room.ResultSent || room.Seats.Count == 0 || room.Goals.Count == 0)
				{
					return new List<RoomNote>();
				}
				room.ResultSent = true;
				goals.AddRange(room.Goals);
				seats.AddRange(room.Seats);
				foreach (Seat seat in room.Seats)
				{
					users.Add(seat.UserNum);
				}
			}
			byte[] result = GameResult(goals, seats);
			TlLog.Info("room result players " + seats.Count);
			return NotesFor(users, result);
		}

		private static void NoteGoalWindow(int roomId)
		{
			bool all = false;
			bool first = false;
			uint anchor = 0;
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room) || room.ResultSent)
				{
					return;
				}
				int done = room.Goals.Count;
				all = room.Seats.Count > 0 && done >= room.Seats.Count;
				// Any goal that lands while no window is armed opens one.  Keying
				// this on done == 1 meant that a leftover window (or a goal that
				// arrived while the previous round was still unwinding) silently
				// disabled the countdown, and the match never reached the result
				// screen -- the "stuck before settlement" hang.
				first = done > 0 && room.GoalWindow == null;
				if (first && room.Goals.Count > 0)
				{
					anchor = room.Goals[0].Milliseconds;
				}
			}
			if (all)
			{
				PublishResult(roomId);
				return;
			}
			if (!first)
			{
				return;
			}
			List<int> users = RoomUsers(roomId);
			if (users.Count > 0)
			{
				// The countdown UI starts only from this packet. The u32 is the finisher's race
				// clock in milliseconds, so the digits open on 10 and tick down with the race.
				byte[] henry = new TlWriter((int)TlAgentPacket.START_TIME_OUT_COUNT).U32(anchor).U8(10).Payload();
				SendRoomNotes(NotesFor(users, henry));
				TlLog.Info("room henry " + anchor + " sec 10");
			}
			// Henry's count shows 10, then keeps moving for a short settle, so the window is 12 seconds.
			Timer window = new Timer(delegate(object state) { PublishResult(roomId); }, null, 12000, Timeout.Infinite);
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room) || room.ResultSent)
				{
					window.Dispose();
					return;
				}
				if (room.GoalWindow != null)
				{
					room.GoalWindow.Dispose();
				}
				room.GoalWindow = window;
			}
			TlLog.Info("room goal window 12s");
		}

		private static void PublishResult(int roomId)
		{
			List<RoomNote> notes = FinishRaceNotes(roomId);
			bool arm = false;
			lock (RoomsLock)
			{
				GameRoom room;
				if (Rooms.TryGetValue(roomId, out room))
				{
					// The window is cleared whatever happens below.  If it stayed
					// armed after an empty publish, the next round's first finisher
					// would find GoalWindow != null and no countdown would ever open.
					if (room.GoalWindow != null)
					{
						room.GoalWindow.Dispose();
						room.GoalWindow = null;
					}
					if (notes.Count > 0 && !room.ReturnArmed)
					{
						room.ReturnArmed = true;
						arm = true;
					}
				}
			}
			if (notes.Count == 0)
			{
				TlLog.Info("room result skipped " + roomId);
				return;
			}
			SendRoomNotes(notes);
			if (arm)
			{
				// The timer must be reachable from the room.  A bare
				// `new Timer(...)` has no live reference, so the GC may collect it
				// before the 8 seconds elapse and the callback never runs.
				Timer back = new Timer(delegate(object state) { ReturnToRoom(roomId); }, null, 8000, Timeout.Infinite);
				lock (RoomsLock)
				{
					GameRoom room;
					if (Rooms.TryGetValue(roomId, out room))
					{
						if (room.ReturnTimer != null)
						{
							room.ReturnTimer.Dispose();
						}
						room.ReturnTimer = back;
					}
					else
					{
						back.Dispose();
					}
				}
			}
		}

		private static void ReturnToRoom(int roomId)
		{
			lock (RoomsLock)
			{
				GameRoom room;
				if (Rooms.TryGetValue(roomId, out room) && room.ReturnTimer != null)
				{
					room.ReturnTimer.Dispose();
					room.ReturnTimer = null;
				}
			}
			List<int> users = RoomUsers(roomId);
			if (users.Count == 0)
			{
				TlLog.Info("room back skipped " + roomId + " no users");
				return;
			}
			// 694 asks to leave. The frame only leaves once the result board has finished and this
			// empty notify has armed the room-result flag. Without it the board stays up.
			SendRoomNotes(NotesFor(users, new TlWriter((int)TlAgentPacket.EMBLEM_ROOM_RESULT_FOR_MISSION_CHECK_NOTIFY).Payload()));
			SendRoomNotes(NotesFor(users, new TlWriter((int)TlAgentPacket.MOVE_TO_GAME_ROOM).Payload()));
			TlLog.Info("room back " + roomId);
		}

		// ------------------------------------------------------------------
		// Team result layout -- settled on 2026-11-23 after four clean rounds.
		//
		// Three things had to be right at the same time.  Changing only one of
		// them left the board blank or killed the client:
		//
		//   1. The row team byte is 0-based (0 = red, 1 = blue).  It is NOT the
		//      1/2 that op 549/550 carries.  With 1-based ids the second row
		//      reaches index 2 and the client dies at the result screen; with
		//      0-based ids the two avatars stand on separate podium slots.
		//   2. flag2 must be set and carry one 12-byte record per team.  The
		//      client pushes those records into a vector (0x9437a0) and hands
		//      that vector to the result UI as argument #2 (0x963279).  The
		//      board builds one group per record, so with no records there is
		//      no group for a row to land in and the table stays empty no
		//      matter what the row team byte says.
		//   3. The 8 second "leave the board" timer must be rooted on the room
		//      (GameRoom.ReturnTimer), otherwise the GC may collect it and the
		//      client sits on the result board until it is killed by hand.
		//
		// Record shape: { u32 team id, u32 winner flag, u32 score }.  The u16
		// after the vector is the winning team, the trailing u8 is unused.
		// ------------------------------------------------------------------

		/// <summary>
		/// 0-based team id of the player who finished first.  The server keeps no
		/// team score of its own, so the winning team is simply the team that owns
		/// the fastest finisher -- which is also what the podium should show.
		/// </summary>
		private static int WinnerTeam(List<GoalMark> goals, List<Seat> seats)
		{
			GoalMark best = null;
			foreach (GoalMark goal in goals)
			{
				if (best == null || goal.Milliseconds < best.Milliseconds)
				{
					best = goal;
				}
			}
			if (best == null)
			{
				return 0;
			}
			foreach (Seat seat in seats)
			{
				if (seat.UserNum == best.UserNum)
				{
					int stored = seat.Team > 0 ? seat.Team : 1 + (seat.Index & 1);
					return stored - 1;
				}
			}
			return 0;
		}

		private static byte[] GameResult(List<GoalMark> goals, List<Seat> seats)
		{
			goals.Sort(delegate(GoalMark a, GoalMark b) { return a.Milliseconds.CompareTo(b.Milliseconds); });
			List<Seat> order = new List<Seat>();
			foreach (GoalMark goal in goals)
			{
				foreach (Seat seat in seats)
				{
					if (seat.UserNum == goal.UserNum)
					{
						order.Add(seat);
						break;
					}
				}
			}
			foreach (Seat seat in seats)
			{
				bool listed = false;
				foreach (Seat have in order)
				{
					if (have.UserNum == seat.UserNum)
					{
						listed = true;
						break;
					}
				}
				if (!listed)
				{
					order.Add(seat);
				}
			}
			int winner = WinnerTeam(goals, seats);
			TlWriter w = new TlWriter((int)TlAgentPacket.UNK_683);
			w.Bool(false);
			// flag2 = 1: u32 n, then n records through the 0x921440 reader
			// (it pushes 0xC, so 12 bytes each), then a u16 and a u8.  One
			// record per team is what gives the board its two groups.
			w.U8(1);
			w.U32(2);
			for (int t = 0; t < 2; t++)
			{
				w.U32(t).U32(t == winner ? 1 : 0).U32(0);
			}
			w.U16(winner);
			w.U8(0);
			w.U8(order.Count);
			TlLog.Info("room result winner team " + winner + " players " + order.Count);
			int place = 1;
			foreach (Seat seat in order)
			{
				uint ms = 3600000;
				foreach (GoalMark goal in goals)
				{
					if (goal.UserNum == seat.UserNum)
					{
						ms = goal.Milliseconds;
						break;
					}
				}
				// The client stores this first u32 as the result time and sorts the board by it.
				// The next u16 is the EXP the result row shows and adds. The u16 after the time is the TR.
				bool finished = ms != 3600000;
				int exp = RaceExp(place, finished);
				int tr = RaceTr(place, finished);
				// 0-based on purpose: the result row uses 0/1 while op 549/550
				// uses 1/2, so the seat value has to be shifted down by one.
				int stored = seat.Team > 0 ? seat.Team : 1 + (seat.Index & 1);
				int team = stored - 1;
				w.U32(ms).U8(place).U8(seat.Index);
				w.U16(exp);
				w.U32(ms).U16(tr).U32(0).U32(0).U32(0);
				if (Database != null)
				{
					Database.AddPlayReward(seat.UserNum, exp, tr);
				}
				TlLog.Info("room reward user " + seat.UserNum + " place " + place + " exp " + exp + " tr " + tr + " team " + team + " (seat " + seat.Team + ")");
				w.U8(team).U8(0).U16(0).U16(0).U32(0);
				// One entry in each list so the result screen has a row object to read.
				w.U32(1).U32(0).U32(1).U32(0).Zeros(28).U32(0);
				place++;
			}
			w.U32(0);
			return w.Payload();
		}

		private static int RaceExp(int place, bool finished)
		{
			if (!finished)
			{
				return 15;
			}
			if (place <= 1)
			{
				return 100;
			}
			if (place == 2)
			{
				return 70;
			}
			if (place == 3)
			{
				return 50;
			}
			return 30;
		}

		private static int RaceTr(int place, bool finished)
		{
			if (!finished)
			{
				return 10;
			}
			if (place <= 1)
			{
				return 60;
			}
			if (place == 2)
			{
				return 40;
			}
			if (place == 3)
			{
				return 30;
			}
			return 20;
		}

		private static List<RoomNote> OpenRoom(int userNum, GameRoom room, byte[] card, string name)
		{
			List<KeyValuePair<int, int>> kicks = new List<KeyValuePair<int, int>>();
			lock (RoomsLock)
			{
				List<GameRoom> existing = new List<GameRoom>(Rooms.Values);
				foreach (GameRoom one in existing)
				{
					for (int i = one.Seats.Count - 1; i >= 0; i--)
					{
						if (one.Seats[i].UserNum == userNum)
						{
							one.Seats.RemoveAt(i);
						}
					}
					if (one.Seats.Count == 0)
					{
						Rooms.Remove(one.Id);
					}
				}
				GameRoom old;
				if (Rooms.TryGetValue(room.Id, out old))
				{
					foreach (Seat seat in old.Seats)
					{
						kicks.Add(new KeyValuePair<int, int>(seat.UserNum, seat.Index));
					}
					Rooms.Remove(room.Id);
				}
				room.Seats.Clear();
				// The host of a team room starts on red so the room already looks
				// like a match the instant it is created.
				room.Seats.Add(new Seat { UserNum = userNum, Index = 0, Name = name, Card = card, Team = room.Team ? 1 : 0 });
				Rooms[room.Id] = room;
			}
			List<RoomNote> notes = new List<RoomNote>();
			foreach (KeyValuePair<int, int> kick in kicks)
			{
				ClearSeatSession(kick.Key);
				notes.AddRange(NotesFor(new List<int> { kick.Key }, new TlWriter((int)TlAgentPacket.WAIT_PLAYER_OUT).U8(kick.Value).Payload()));
			}
			return notes;
		}

		private sealed class JoinResult
		{
			public byte[] Fail;
			public readonly List<byte[]> Self = new List<byte[]>();
			public List<RoomNote> Others = new List<RoomNote>();
		}

		private static JoinResult JoinRoom(Session session, TlCharacter me, int roomId, string password)
		{
			JoinResult result = new JoinResult();
			int userNum = session.AccountId ?? 0;
			string name = me != null ? me.Nickname : "";
			List<int> others = new List<int>();
			List<byte[]> present = new List<byte[]>();
			GameRoom room = null;
			int index = 0;
			int master = 0;
			int teamOfJoiner = 0;
			byte[] card = null;
			lock (RoomsLock)
			{
				if (Seated(userNum))
				{
					result.Fail = EnterRoomFail(MakeRoomFailAlready, false);
					return result;
				}
				GameRoom found;
				if (!Rooms.TryGetValue(roomId, out found) || found.Seats.Count == 0)
				{
					result.Fail = EnterRoomFail(EnterRoomMissing, false);
					return result;
				}
				if (found.Seats.Count >= found.Max)
				{
					result.Fail = EnterRoomFail(EnterRoomFull, true);
					return result;
				}
				if (!string.IsNullOrEmpty(found.Password) && found.Password != (password ?? ""))
				{
					result.Fail = EnterRoomFail(EnterRoomPassword, true);
					return result;
				}
				while (HasIndex(found, index))
				{
					index++;
				}
				foreach (Seat seat in found.Seats)
				{
					others.Add(seat.UserNum);
					present.Add(seat.Card);
				}
				card = NewRoomUser(userNum, name, me, index, session.UdpBlock);
				int seatTeam = PickTeam(found);
				found.Seats.Add(new Seat { UserNum = userNum, Index = index, Name = name, Card = card, Team = seatTeam });
				room = found;
				master = found.Master;
				teamOfJoiner = seatTeam;
			}
			session.GameIndex = index;
			session.RoomId = room.Id;
			result.Self.Add(new TlWriter((int)TlAgentPacket.ROOM_USER_LIST_CLEAR).Payload());
			result.Self.Add(new TlWriter((int)TlAgentPacket.ROOM_USER_LIST).U32(0).Payload());
			result.Self.Add(EnterMadeRoom(room.Kind, room.Max, room.Id, room.Map, room.Title, team: room.Team, tread: room.Tread, item: room.Item, myIndex: index));
			result.Self.AddRange(present);
			result.Self.Add(card);
			result.Self.Add(new TlWriter((int)TlAgentPacket.SET_MASTER).U8(master).Payload());
			result.Others = NotesFor(others, card);
			if (teamOfJoiner > 0)
			{
				// The joiner needs its own 550 too, otherwise its team column stays
				// empty until the player clicks a team button by hand.
				byte[] teamNote = TeamNote(index, teamOfJoiner);
				result.Self.Add(teamNote);
				result.Others.AddRange(NotesFor(others, teamNote));
			}
			TlLog.Info("room join " + roomId + " index " + index + " team " + teamOfJoiner);
			return result;
		}

		private static JoinResult EnterShared(Session session, TlCharacter me, int roomId, int kind, int max, int map, string title, int farmUnique = 0)
		{
			JoinResult result = new JoinResult();
			int userNum = session.AccountId ?? 0;
			string name = me != null ? me.Nickname : "";
			List<int> others = new List<int>();
			List<byte[]> present = new List<byte[]>();
			int index = 0;
			int master = 0;
			byte[] card = null;
			lock (RoomsLock)
			{
				if (Seated(userNum))
				{
					result.Fail = EnterRoomFail(MakeRoomFailAlready, false);
					return result;
				}
				GameRoom found;
				if (!Rooms.TryGetValue(roomId, out found) || found.Seats.Count == 0)
				{
					found = new GameRoom
					{
						Id = roomId,
						Kind = kind,
						Max = max,
						Title = title,
						Password = "",
						Map = map,
						Master = 0
					};
					Rooms[roomId] = found;
				}
				if (found.Seats.Count >= found.Max)
				{
					result.Fail = EnterRoomFail(EnterRoomFull, true);
					return result;
				}
				while (HasIndex(found, index))
				{
					index++;
				}
				foreach (Seat seat in found.Seats)
				{
					others.Add(seat.UserNum);
					present.Add(seat.Card);
				}
				card = NewRoomUser(userNum, name, me, index, session.UdpBlock);
				found.Seats.Add(new Seat { UserNum = userNum, Index = index, Name = name, Card = card });
				if (found.Seats.Count == 1)
				{
					found.Master = index;
				}
				master = found.Master;
			}
			session.GameIndex = index;
			session.RoomId = roomId;
			result.Self.Add(new TlWriter((int)TlAgentPacket.ROOM_USER_LIST_CLEAR).Payload());
			result.Self.Add(new TlWriter((int)TlAgentPacket.ROOM_USER_LIST).U32(0).Payload());
			if (kind == GameKindFarm)
			{
				result.Self.Add(EnterFarmRoom(roomId, farmUnique > 0 ? farmUnique : userNum, title, me, index));
			}
			else
			{
				result.Self.Add(EnterMadeRoom(kind, max, roomId, map, title, false, false, false, index));
			}
			result.Self.AddRange(present);
			result.Self.Add(card);
			result.Self.Add(new TlWriter((int)TlAgentPacket.SET_MASTER).U8(master).Payload());
			result.Others = NotesFor(others, card);
			return result;
		}

		// Which room is this user sitting in? TakeSeat() finds it the same way,
		// but the callers below need the id BEFORE the seat is removed.
		private static int RoomOf(int userNum)
		{
			if (userNum <= 0)
			{
				return 0;
			}
			lock (RoomsLock)
			{
				foreach (GameRoom room in Rooms.Values)
				{
					foreach (Seat seat in room.Seats)
					{
						if (seat.UserNum == userNum)
						{
							return room.Id;
						}
					}
				}
			}
			return 0;
		}

		// A talking farm belongs to the FARM, not to the room session: in the retail
		// game the chat room dies with its host. Ours stayed open forever, so after
		// the owner walked out the op16 poll kept answering with the row and every
		// visitor still saw 「チャット室ON」 (and could keep joining). Close it the
		// moment the owner leaves the farm room -- both the explicit LEAVE_ROOM_REQ
		// and the socket-drop path call this.
		//
		// Only the owner counts: farmUnique == the room's farm id == the owner's
		// account id (HandleFarm op 0 derives the room as 900000 + 53 + farmUnique).
		// FROZEN v42 -- 聊天农场必须跟农场主一起关。
		// 两个钩子都不能删：LEAVE_ROOM_REQ（RoomId 清零前抓 wasRoom）和断线路径
		// （TakeSeat 之前先用 RoomOf 反查）。只认农场主，访客离开不关。
		private static void CloseChatFarmOnLeave(int roomId, int userNum)
		{
			if (roomId <= 0 || userNum <= 0)
			{
				return;
			}
			if (roomId < 900000 + GameKindFarm)
			{
				return;
			}
			int farmUnique = roomId - 900000 - GameKindFarm;
			if (farmUnique <= 0 || farmUnique != userNum)
			{
				return;
			}
			if (!FarmTalkingOf(farmUnique))
			{
				return;
			}
			SetFarmTalkingOf(farmUnique, false);
			string farmName = FarmNameOf(farmUnique, "");
			List<int> still = RoomUsers(roomId);
			if (still.Count > 0)
			{
				// Everyone still standing in the farm gets the same two packets the
				// 724 toggle sends, so their HUD flips back to 「チャット室OFF」
				// immediately instead of on the next poll.
				SendRoomNotes(NotesFor(still, FarmWrap((int)TlAgentPacket.FARM_CHANGE_TALKING_MODE,
					FarmTalkingModeBody(farmUnique, FarmMaxOf(farmUnique), false, farmName))));
				SendRoomNotes(NotesFor(still, FarmInfo(farmUnique, farmName, true)));
			}
			TlLog.Info("chat farm " + farmUnique + " auto-closed: owner " + userNum
				+ " left room " + roomId + " (" + still.Count + " still inside)");
		}

		// ==================================================================
		// ★ v127 -- 开局门禁：三种比赛各自独立判定，互不影响
		//
		// 分组原则（用户要求）：团体战 / 个人赛 / 接力赛 三个门禁完全分开，
		// 改坏一个不会连带错掉另外两个。所以这里是三个独立方法，
		// 由一个只负责"分流"的 CheckStartGate 调用。
		//
		// 错误码与客户端文案的对应（反汇编实证，见 sub575 处注释）：
		//   StartGateNeedMorePlayers = 0 -> 「人員不足です。」
		//   StartGateNotReady        = 1 -> 「Ready状態の人がいません。」
		//   StartGateOk              = -1 -> 放行，由调用方发 REQUEST_START_COUNTING_ACK
		// ==================================================================
		private const int StartGateErrorOpcode = 583;
		private const int StartGateOk = -1;
		private const int StartGateNeedMorePlayers = 0;
		private const int StartGateNotReady = 1;

		private static int CheckStartGate(GameRoom room, List<Seat> seats, int masterIndex, out string why)
		{
			// kind 0 = 8人团体战，1 = 20人个人赛，2 = 接力赛。
			// （日志实证：三种比赛 make room 的 tread 全是 1，只有 Kind 能区分。）
			if (room.Kind == 2)
			{
				return RelayStartGate(room, seats, masterIndex, out why);
			}
			if (room.Kind == 0)
			{
				return TeamStartGate(room, seats, masterIndex, out why);
			}
			return SoloStartGate(room, seats, masterIndex, out why);
		}

		// ---- 个人赛（kind 1）----------------------------------------------
		// 规则：
		//   1) 房里只有房主自己                       -> 人員不足です。
		//   2) 只有房主 + 另一个玩家，且该玩家没准备   -> Ready状態の人がいません。
		//   3) 房主 + 其他玩家全部按了准备             -> 开始
		// 房主点开始即视为已准备（客户端"开始"按钮就是房主的准备）。
		private static int SoloStartGate(GameRoom room, List<Seat> seats, int masterIndex, out string why)
		{
			int players = seats.Count;
			if (players < 2)
			{
				why = "solo insufficient players=" + players;
				return StartGateNeedMorePlayers;
			}
			string notReady = UnreadyOthers(seats, masterIndex);
			if (notReady != null)
			{
				why = "solo not ready " + notReady + " players=" + players;
				return StartGateNotReady;
			}
			why = null;
			return StartGateOk;
		}

		// ---- 团体战（kind 0）----------------------------------------------
		// 规则：
		//   1) 房里只有房主自己 -> 人員不足です。
		//   2) 房里只有房主 + 一个玩家，且这个玩家和房主选了同一个队伍
		//      -> 人数不够（没有第二支队伍，没法开团体战）-> 人員不足です。
		//   3) 有人没准备 -> Ready状態の人がいません。
		//   4) 其他人都准备了 -> 开始
		//
		// ★ 团队分组修复（v126 起并入 v127）：
		//   以前 sub575 从不读 Seat.Ready（全源码只有 sub543 写它），
		//   导致后续玩家进房不按准备房主也能开始。这里补上。
		private static int TeamStartGate(GameRoom room, List<Seat> seats, int masterIndex, out string why)
		{
			int players = seats.Count;
			if (players < 2)
			{
				why = "team insufficient players=" + players;
				return StartGateNeedMorePlayers;
			}
			// 只有两个人时，若都挤在同一队，等于没有对手队 -> 人数不足。
			if (players == 2)
			{
				Seat master = FindSeat(seats, masterIndex);
				Seat other = null;
				foreach (Seat seat in seats)
				{
					if (seat.Index != masterIndex)
					{
						other = seat;
						break;
					}
				}
				bool sameTeam = master != null && other != null
					&& master.Team != 0 && master.Team == other.Team;
				if (sameTeam)
				{
					why = "team insufficient same team " + master.Team + " players=" + players;
					return StartGateNeedMorePlayers;
				}
			}
			string notReady = UnreadyOthers(seats, masterIndex);
			if (notReady != null)
			{
				why = "team not ready " + notReady + " players=" + players;
				return StartGateNotReady;
			}
			why = null;
			return StartGateOk;
		}

		// ---- 接力赛（kind 2）----------------------------------------------
		// 规则（v132，按「现实接力赛」口径 · 用户给出的四行场景为准）：
		//   1) 房里只有房主自己 -> 人員不足です。
		//   2) 实际凑出的队伍数 < 2 -> 人員不足です。（至少两个队伍才能开赛）
		//   3) 队伍数够了，但房里还有人没选队伍（TeamPicked == false）
		//      -> Ready状態の人がいません。（他还没就位，先让他入队）
		//   4) 已开的队伍里只要有一队没凑满 RelayTeamSize 人
		//      -> 人員不足です。（1 人 1 队跑不起来，也是不平衡）
		//   5) 以上全过，除房主外都按了准备 -> 开始
		//
		// 判定顺序很关键：3 在 4 之前。这样
		//   A1+B1+另有2人未选队 -> Ready（还没入队）
		//   A2+B2（都入队但都不足 3 人）-> 人員不足
		//   A1+B5（不平衡）-> 人員不足
		//   A3+B3 全准备 -> 开始
		// 客户端选队码 3..20 = 6 队 × 3 个棒次，所以单队上限就是 3，
		// 「每队 >= 3」等价于「每队正好 3」，天然平衡。
		private const int RelayTeamSize = 3;

		// 接力赛至少需要凑出的队伍数。
		private const int RelayMinTeams = 2;

		private static int RelayStartGate(GameRoom room, List<Seat> seats, int masterIndex, out string why)
		{
			int players = seats.Count;
			if (players < 2)
			{
				why = "relay insufficient players=" + players;
				return StartGateNeedMorePlayers;
			}
			// teamCount[1..6] = A..F 各队人数；pickedTeams = 实际凑出的队伍数。
			int[] teamCount = new int[7];
			int unpicked = 0;
			foreach (Seat seat in seats)
			{
				if (seat.TeamPicked && seat.Team >= 1 && seat.Team <= 6)
				{
					teamCount[seat.Team]++;
				}
				else
				{
					unpicked++;
				}
			}
			int pickedTeams = 0;
			string breakdown = "";
			for (int t = 1; t <= 6; t++)
			{
				breakdown += t + ":" + teamCount[t] + " ";
				if (teamCount[t] > 0)
				{
					pickedTeams++;
				}
			}
			// 规则 2：至少两个队伍。
			if (pickedTeams < RelayMinTeams)
			{
				why = "relay need at least " + RelayMinTeams + " teams, picked=" + pickedTeams
					+ " teams[" + breakdown.Trim() + "] players=" + players;
				return StartGateNeedMorePlayers;
			}
			// 规则 3（先于满员检查）：还有人没选队伍 -> 未准备。
			if (unpicked > 0)
			{
				why = "relay unpicked=" + unpicked + " teams[" + breakdown.Trim()
					+ "] players=" + players;
				return StartGateNotReady;
			}
			// 规则 4：已开队伍每队都要凑满 RelayTeamSize 人（1 人 1 队跑不起来）。
			foreach (Seat seat in seats)
			{
				if (seat.TeamPicked && seat.Team >= 1 && seat.Team <= 6
					&& teamCount[seat.Team] < RelayTeamSize)
				{
					why = "relay team " + seat.Team + " only " + teamCount[seat.Team]
						+ "/" + RelayTeamSize + " teams[" + breakdown.Trim()
						+ "] players=" + players;
					return StartGateNeedMorePlayers;
				}
			}
			// 规则 5：除房主外所有入队的人都要按准备。
			//
			// ★ v148 -- 接力赛不再以 Seat.Ready 作为硬门禁（取证结论）。
			//
			// 实测日志 20261213_161930_tl.log（6 人在接力赛房间反复点准备
			// + 连点开始 37 次）：
			//     room sub 518 × 8        （心跳）
			//     room sub 538 × 0        （上一版猜的入口，根本没出现）
			//     hex=FF-20-02 × 0        （顶层 544 Ready，0 条）
			//     room ready  × 0
			// 而同一台机器上个人赛会话（20261211_232232_tl.log）里
			//     hex=FF-20-02 × 14       room ready × 7
			// 客户端在个人赛房间点准备会发顶层 544 = FF-20-02-<index>-<ready>。
			//
			// 结论：**接力赛房间的「准备」是纯客户端本地状态**，客户端不向
			// 服务端上报，服务端手里永远拿不到任何 Ready 信号。所以这一条
			// 硬门禁在接力赛里永远不可能通过 —— 这就是「显示都准备好了、
			// 点开始却弹 Ready状態の人がいません」的最终原因，不是漏包，
			// 而是这个信号在协议上就不存在。
			//
			// 处理：接力赛只在「有人明确发过 Ready=0（取消准备）」时才拦；
			// 全房都没上报过时视为已准备（依赖上面三条人数/分队门禁兜底）。
			int explicitUnready = 0;
			string dump2 = "";
			foreach (Seat seat in seats)
			{
				dump2 += "[i" + seat.Index + " t" + seat.Team
					+ (seat.TeamPicked ? "P" : "-")
					+ (seat.Ready ? "R" : "-") + "]";
				if (seat.Index != masterIndex && seat.ReadyDenied)
				{
					explicitUnready++;
				}
			}
			if (explicitUnready > 0)
			{
				why = "relay member explicitly unready count=" + explicitUnready
					+ " seats=" + dump2 + " players=" + players;
				return StartGateNotReady;
			}
			why = null;
			return StartGateOk;
		}

		private static Seat FindSeat(List<Seat> seats, int index)
		{
			foreach (Seat seat in seats)
			{
				if (seat.Index == index)
				{
					return seat;
				}
			}
			return null;
		}

		// 返回第一个"除房主外还没准备"的座位描述，全准备了返回 null。
		private static string UnreadyOthers(List<Seat> seats, int masterIndex)
		{
			foreach (Seat seat in seats)
			{
				if (seat.Index != masterIndex && !seat.Ready)
				{
					return "index=" + seat.Index;
				}
			}
			return null;
		}

		// ==================================================================
		// ★ v128 -- 个人赛「单人点开始」取证结论（关键，别再盲改）
		//
		// 实测日志（20261207_215336_tl.log）：22:12:41 建 kind 1 房，
		// 到 22:13:25 才出现第一条 room start counting，中间【零条】
		// room start denied —— 证明个人赛只有房主时，房主点"开始"
		// 客户端【本地弹窗、根本不发 sub575】。
		//
		// 反汇编原因（0x735510，点开始按钮）：
		//   0x7355D2  mov cl,[esi+0x1b9]   ← survivalmode 开关
		//   0x7355E0  je  0x735669         ← 开关==0 时【跳过人数检查】
		//   0x7355DA  mov eax,[eax+0x1e8]  ← 每队人数（单例构造 0x5B9C36 写 9）
		//   0x7355E6  mov ecx,[edi+0x1108] ← 座位计数
		//   0x7355ED  cmp ecx,eax-1 / jge  ← 达标同样跳过
		//   0x7355F1  push 0xb1f93c        ← 人员不足（只有走进去才会弹这句）
		//   0x735669..0x735673             ← 落到这里弹 Ready 状態
		// 三个客户端该字段默认全被 xor 清零：
		//   2011: 0x569B2A xor ebx,ebx → 0x569B44 mov [esi+0x1b9],bl
		//   2013: 0x6E0604/0x6E0623 按 "true"/"false" 写 [ebp+0x1bd]
		//   CN  : 0x5E5EA7 mov [esi+0x1bd],bl
		// 而服务端下发的 settings 里没有 survivalmode 这一行，
		// 所以 GetUserSystemInfo 取默认 → 开关 0 → 单人时人数检查被跳过。
		//
		// 结论：单人时 [room+0x1108]=0，客户端认为"房里没有就绪玩家"，
		// 所以走 0x735673 弹 FAILED_START_GAME_READY_PLAYER。
		//
		// ★ 服务端能做的（v128，已实测取证，不猜）：
		//   [room+0x1108] 统计的是"座位对象自身的 seat+0x5c 标志"，
		//   由客户端本地 UI 维护，服务端发的 READY_STATUS(op544) 只是把
		//   index/ready 交给 [eax+0x840] 虚函数（0x9600A0）由 UI 自行处理，
		//   不保证会写 seat+0x5c。因此【无法】通过发包把 0x1108 从 0 变 1，
		//   也就无法让客户端自己说出"人員不足"。
		//
		//   唯一可控的是 op583（0x960D11 读码后直接 call [edx+0x8d8]，
		//   无任何前置状态门），但它是"服务端主动弹窗"，不是"按开始才弹"。
		//   单人时客户端不发 sub575（实测日志零条 room start denied），
		//   服务端根本收不到"按下开始"这个事件，所以严格意义上的
		//   "只剩房主 + 按下开始才提示"在服务端侧【不可实现】。
		//
		//   当前采取的行为：单人(人数<2)时【服务端不主动弹任何窗】，
		//   保持客户端原生表现；>=2 人时由 SoloStartGate 正确回 code0/code1。
		//   若要让单人按开始弹"人員不足"，需要改客户端
		//   （把 0x7355D2 的 mov cl,[esi+0x1b9] 改成固定 ; 或绕过
		//     0x7355E0 的 je 0x735669，强制走人数检查分支）——
		//   这属于客户端补丁，需另外确认后再做。
		// ==================================================================

		private static List<int> RoomUsers(int roomId)
		{
			List<int> users = new List<int>();
			if (roomId <= 0)
			{
				return users;
			}
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room))
				{
					return users;
				}
				foreach (Seat seat in room.Seats)
				{
					users.Add(seat.UserNum);
				}
			}
			return users;
		}

		private static byte[] RoomBrowser(int kind, int battle, int tread, int item, int page, int perPage)
		{
			if (perPage <= 0 || perPage > 30)
			{
				perPage = 9;
			}
			if (page < 0)
			{
				page = 0;
			}
			List<GameRoom> matched = new List<GameRoom>();
			lock (RoomsLock)
			{
				foreach (GameRoom room in Rooms.Values)
				{
					if (room.Kind == kind && room.Seats.Count > 0 && RoomMatches(room, battle, tread, item))
					{
						matched.Add(room);
					}
				}
			}
			matched.Sort(delegate(GameRoom a, GameRoom b) { return a.Id.CompareTo(b.Id); });
			int start = page * perPage;
			int shown = start < matched.Count ? Math.Min(perPage, matched.Count - start) : 0;
			TlWriter w = new TlWriter((int)TlAgentPacket.UNK_116).U8(kind).U32(0).U32(0).U8(shown);
			for (int i = 0; i < shown; i++)
			{
				GameRoom room = matched[start + i];
				string owner = room.Seats[0].Name ?? "";
				w.U32((uint)room.Id).String(room.Title ?? "").Bool(string.IsNullOrEmpty(room.Password)).String(owner);
				w.U8(room.Seats.Count).U8(room.Max).Bool(room.Team).Bool(room.Tread).Bool(room.Item).U16(room.Map).U32(0);
				w.Bool(false).Bool(false).Bool(false).Bool(false).U8(0).U8(0).U8(0).U32(0);
			}
			TlLog.Info("room list kind " + kind + " battle " + battle + " tread " + tread + " item " + item + " page " + page + " -> " + shown + "/" + matched.Count);
			return w.Payload();
		}

		private static void MarkRoom(Session session, bool park)
		{
			if (session.AccountId == null)
			{
				return;
			}
			int userNum = session.AccountId.Value;
			lock (SendLock)
			{
				if (park)
				{
					InPark.Add(userNum);
					InRoom.Remove(userNum);
				}
				else
				{
					InRoom.Add(userNum);
					InPark.Remove(userNum);
				}
			}
		}

		private static void ClearRoom(Session session)
		{
			if (session.AccountId == null)
			{
				return;
			}
			lock (SendLock)
			{
				InRoom.Remove(session.AccountId.Value);
				InPark.Remove(session.AccountId.Value);
			}
		}

		public static void BroadcastNotice(string text)
		{
			if (string.IsNullOrEmpty(text))
			{
				return;
			}
			byte[] payload = new TlWriter((int)TlAgentPacket.NOTICE_MSG).String(text).Payload();
			Live[] copy;
			lock (SendLock)
			{
				copy = Lives.ToArray();
			}
			int sent = 0;
			foreach (Live live in copy)
			{
				try
				{
					Send(live.Stream, live.Link, payload);
					sent++;
				}
				catch (Exception ex)
				{
					TlLog.Warn("notice failed: " + ex.Message);
				}
			}
			TlLog.Info("notice to " + sent + " client(s): " + text);
		}

		private static void Send(NetworkStream stream, TlLink link, byte[] payload)
		{
			lock (SendLock)
			{
				byte[] frame = link.Wrap(payload);
				stream.Write(frame, 0, frame.Length);
			}
			// friendopt.ini: sendlog=1 -> one line per outbound packet.
			// The park-clown crash happens with NO further request in the log,
			// so the only way to see what killed the client is to record what
			// we wrote last. Cached for a second so the ini can be flipped
			// without restarting the server.
			if (SendTraceOn())
			{
				TlLog.Info("SEND len=" + payload.Length + " hex=" + HexOf(payload, 0, 64));
			}
		}

		private static bool sendTraceCache;
		private static DateTime sendTraceAt = DateTime.MinValue;

		private static bool SendTraceOn()
		{
			DateTime now = DateTime.UtcNow;
			if ((now - sendTraceAt).TotalSeconds >= 1.0)
			{
				sendTraceAt = now;
				sendTraceCache = FriendOpt("sendlog", "0") == "1";
			}
			return sendTraceCache;
		}

		private static void Handle(NetworkStream stream, TlLink link, TlDb db, Session session, string remote, int op, TlReader reader)
		{
			if (op == (int)TlAgentPacket.KEEPALIVE || op == (int)TlAgentPacket.SEED_OFF_REQ)
			{
				if (op == (int)TlAgentPacket.SEED_OFF_REQ)
				{
					session.SeedConsumed = true;
				}
				return;
			}
			if (op == (int)TlAgentPacket.CLIENT_HASH_CHECK_REQ)
			{
				int constA = reader.U8();
				int b0 = reader.U8();
				int constB = b0 == 0xFF ? reader.U16() : b0;
				string version = reader.String();
				TlLog.Info("hash " + version + " constants " + constA + "/" + constB);
				Send(stream, link, new TlWriter((int)TlAgentPacket.CLIENT_HASH_CHECK_ACK).U8(1).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.LOGIN_REQ)
			{
				// snda copies the Password and DynamicPassword boxes into strings 2 and 3.
				string a = reader.String();
				string password = reader.String();
				string dynamicPassword = reader.String();
				bool rejected;
				int accountId = db.Login(a, password, out rejected);
				if (rejected)
				{
					TlLog.Info("login " + a + " rejected");
					Send(stream, link, new TlWriter((int)TlAgentPacket.LOGIN_ACK).U32(1).U32(0).Payload());
					return;
				}
				string shown = a;
				List<TlCharacter> mine = db.ListCharacters(accountId);
				if (mine.Count > 0 && !string.IsNullOrEmpty(mine[0].Nickname))
				{
					shown = mine[0].Nickname;
				}
				MarkOnline(session, stream, accountId, shown);
				TlLog.Info("login " + a + " auth=" + accountId + " dynamic=" + dynamicPassword.Length);
				TlWriter ack = new TlWriter((int)TlAgentPacket.LOGIN_ACK);
				ack.U32(0).U32(2).String("AuthNum").String(accountId.ToString()).String("UserID").String(a);
				Send(stream, link, ack.Payload());
				SendServerTime(stream, link, session, db, true);
				link.EnableObfuscation(Seed);
				session.SeedConsumed = true;
				Send(stream, link, ServerSettings(db));
				Send(stream, link, new TlWriter((int)TlAgentPacket.NOTIFY_MY_UDP_ACK).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.CHARACTER_LIST_REQ)
			{
				ulong auth = reader.U64();
				string user = reader.String();
				List<TlCharacter> chars = db.ListCharacters((int)auth);
				TlLog.Info("character list auth=" + auth + " user=" + user + " count=" + chars.Count);
				TlWriter w = new TlWriter((int)TlAgentPacket.CHARACTER_LIST_ACK).U16(0).U32(chars.Count);
				foreach (TlCharacter ch in chars)
				{
					w.U32(ch.CreatorSetNum).String(ch.Nickname).Bytes(Appearance(ch));
				}
				Send(stream, link, w.Payload());
				return;
			}
			if (op == (int)TlAgentPacket.CREATE_CHARACTER_REQ)
			{
				ulong auth = reader.U64();
				reader.String();
				string nickname = reader.String();
				int setNum = (int)reader.U32();
				TlLog.Info("create " + nickname + " set=" + setNum);
				if (!db.KnowsSet(setNum))
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.CREATE_NEW_CHARACTER_FAILED).U16(4).Payload());
					return;
				}
				int modelId;
				List<TlItem> grant = db.ResolveGrant(setNum, out modelId);
				if (grant == null)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.CREATE_NEW_CHARACTER_FAILED).U16(5).Payload());
					return;
				}
				TlCharacter created = db.CreateCharacter((int)auth, nickname, modelId, setNum, grant);
				if (created == null)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.CREATE_NEW_CHARACTER_FAILED).U16(1).Payload());
					return;				}
				// v59 -- 创建角色即落一条农场记录（farmUnique == fdUserNum）。
				EnsureFarmRowFor(created.Id, nickname);
				session.CharacterSetNum = setNum;
				Send(stream, link, new TlWriter((int)TlAgentPacket.CREATE_CHARACTER_OK).Bytes(Appearance(created)).U32(setNum).String(nickname).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.ENTER_WORLD_REQ)
			{
				reader.U8();
				int b0 = reader.U8();
				if (b0 == 0xFF)
				{
					reader.U16();
				}
				reader.String();
				string user = reader.String();
				ulong auth = reader.U64();
				int setNum = (int)reader.U32();
				session.AccountId = (int)auth;
				session.CharacterSetNum = setNum;
				TlCharacter me = Current(db, session);
				string name = me != null && !string.IsNullOrEmpty(me.Nickname) ? me.Nickname : user;
				MarkOnline(session, stream, (int)auth, name);
				TlLog.Info("enter world user=" + name + " set=" + setNum);
				// FROZEN v117 -- 进世界时对账农场行（建号路径之外的修复入口）：
				//   清号后 userNum 复用、旧行残留的账号在这里被重绑
				//   （name/created 对齐新账号），且必须在下面推送 myFarm
				//   之前完成，客户端拿到的才是本账号的数据。
				EnsureFarmRowFor((int)auth, name);
				// Top up hold-item quests here, but do NOT push quest state.
				//
				// ENTER_WORLD fires before the client has built its quest manager,
				// so a 344/362 sent this early is parsed into nothing.
				//
				// ★ v135：状态由客户端建好 quest manager 后自己发 361，
				//   服务端用行宽正确的 362 整表一次交付（见 NewQuestStateBody）。
				//   这里只播种持有道具。
				if ((int)auth > 0)
				{
					int topped = db.EnsureQuestHoldItems((int)auth);
					if (topped > 0) TlLog.Info("quest hold items topped up user=" + (int)auth + " count=" + topped);
				}
				SendServerTime(stream, link, session, db, false);
				int farmId = session.AccountId ?? 1;
				// silent = true on purpose. This push exists so the client has a
				// valid myFarm before the player ever touches a farm (the park
				// clown's "my farm" row checks the LOCAL copy at click time and
				// never asks the server). Sending it with flag 0 fires the
				// "my farm changed" notify, and because myFarm was empty until
				// now the client reports that as a brand new farm: the
				// MSG_CREATE_FARM_OK popup ("ファームを作成するのに成功しました")
				// that appeared immediately after every login.
				Send(stream, link, FarmInfo(farmId, name, true));
				Send(stream, link, ActiveFuncItems(db, session));
				return;
			}
			if (op == (int)TlAgentPacket.GET_NICKNAME_REQ)
			{
				TlCharacter me = Current(db, session);
				if (me != null)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.ENTER_NEW_NICKNAME_ACK).U32(0).String(me.Nickname).Payload());
				}
				return;
			}
			if (op == (int)TlAgentPacket.GET_EXP_REQ)
			{
				TlCharacter me = Current(db, session);
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_EXP_ACK).U32(0).U32(me != null ? me.Experience : 0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.CLOCK_POLL)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_44).U64((ulong)DateTime.UtcNow.ToFileTimeUtc()).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.GET_AVATAR_REQ)
			{
				// The select screen closes the client unless this model matches the portrait they clicked.
				TlCharacter me = Current(db, session, false);
				byte[] look = me != null ? Appearance(me) : new byte[34];
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_AVATAR_ACK).U32(0).Bytes(look).Payload());
				TlLog.Info("avatar model " + (me != null ? me.ModelId : 0));
				return;
			}
			if (op == (int)TlAgentPacket.GET_ITEM_LIST_REQ)
			{
				int avatar = reader.Remaining >= 2 ? reader.U16() : 0;
				int category = reader.Remaining >= 4 ? reader.I32() : -1;
				TlCharacter me = Current(db, session);
				List<TlItem> items = new List<TlItem>();
				if (me != null)
				{
					foreach (TlItem it in me.Items)
					{
						// avatar=0 is a wildcard ("every avatar"), not "avatar number 0".
						// V68 matched it exactly, so the login-time query returned zero
						// rows and the room inventory rendered empty.
						bool inBucket = avatar <= 0 || it.FdCharacter == avatar || it.FdCharacter == 0;
						bool categoryOk = category < 0 || category == 8888 || it.FdPosition == category;
						if (inBucket && categoryOk)
						{
							items.Add(it);
						}
					}
				}
				Send(stream, link, ItemList(session, avatar, items));
				TlLog.Info("inventory restore user=" + (session.AccountId ?? 0) + " avatar=" + avatar
					+ " category=" + category + " sent=" + items.Count);
				return;
			}
			if (op == (int)TlAgentPacket.GET_USER_PROFILE_REQ)
			{
				// Case 34 is complete at six bytes when every presence flag is 0.
				// A master=1 nickname probe left RemainSize=19 on a 49-byte frame.
				TlWriter w = new TlWriter((int)TlAgentPacket.GET_USER_PROFILE_OK);
				w.U8(0).U8(0).U8(0).U8(0).U8(0).U8(0);
				Send(stream, link, w.Payload());
				return;
			}
			if (op == (int)TlAgentPacket.UNK_115)
			{
				int kind = reader.Remaining > 0 ? reader.U8() : 0;
				int battle = reader.Remaining > 0 ? reader.U8() : 2;
				int tread = reader.Remaining > 0 ? reader.U8() : 2;
				int item = reader.Remaining > 0 ? reader.U8() : 2;
				int grade = reader.Remaining > 0 ? reader.U8() : 255;
				int page = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int perPage = reader.Remaining > 0 ? reader.U8() : 9;
				Send(stream, link, RoomBrowser(kind, battle, tread, item, page, perPage));
				TlLog.Info("room list grade " + grade);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_119)
			{
				Send(stream, link, EnterRoomFail(MakeRoomFailAlready, false));
				return;
			}
			if (op == (int)TlAgentPacket.JOIN_ROOM_REQ)
			{
				int roomId = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				string password = "";
				if (reader.Remaining >= 4)
				{
					try
					{
						password = reader.String();
					}
					catch (EndOfStreamException)
					{
						password = "";
					}
				}
				if (session.AccountId == null || session.AccountId.Value <= 0)
				{
					Send(stream, link, EnterRoomFail(EnterRoomMissing, false));
					TlLog.Info("join room " + roomId + " -> no account");
					return;
				}
				JoinResult joined = JoinRoom(session, Current(db, session), roomId, password);
				if (joined.Fail != null)
				{
					Send(stream, link, joined.Fail);
					TlLog.Info("join room " + roomId + " -> refused");
					return;
				}
				MarkRoom(session, false);
				foreach (byte[] packet in joined.Self)
				{
					Send(stream, link, packet);
				}
				SendRoomNotes(joined.Others);
				TlLog.Info("join room " + roomId + " index " + session.GameIndex + " users " + joined.Self.Count);
				return;
			}
			if (op == (int)TlAgentPacket.MYROOM_ENVELOPE_REQ)
			{
				HandleMyRoom(stream, link, db, session, remote, reader);
				return;
			}
			if (op == (int)TlAgentPacket.CHAOS_CHANNEL_GET_WAR_INFO_REQ)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.CHAOS_CHANNEL_GET_WAR_INFO_OK).U32(0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.UNK_199)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_200).U16(0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.GET_NEW_QUEST_STATE_REQ)
			{
				// ==========================================================
				// ★ v137 -- 361 的应答：整表打底 + 单任务包补登（两者都要）
				//
				// 为什么整表 362 单独不够（v135 实测证明）：
				//   0x5CB530 的每一行都会先做一次「客户端本地是否已知」判定
				//     0x5CB566  lea  ecx,[ebp+4]     ; quest manager 内部容器
				//     0x5CB571  call 0x5BCC00        ; 查这个任务号
				//     0x5CB576  test al, al
				//     0x5CB578  je   0x5CB624        ; 【不在 -> 整行丢弃】
				//                                   只打 "No NewQuest!!!"，不建节点
				//   新登录时客户端本地是空的，所以 362 的每一行都被丢掉，
				//   于是「未完成的也重来、完成的也重来」—— 这就是实测现象。
				//
				//   362 只能【更新已知任务】，不能【建立初始状态】。
				//
				// 所以这里在 362 之后，再逐条补发不经过该闸门的单任务包：
				//   已完成 -> 380 COMPLETE_NEW_QUEST_OK
				//             分发表 0x963E38[380] = 0x95E699 -> call [edx+0x1FC]
				//             -> 0x5C71A0 onRecvCompleteNewQuestOK
				//             0x5C723A call 0x5C62e0  树里没有就【插入】
				//             0x5C7246 mov [eax],5    写入 internal 5 = 完了
				//   未完成 -> 371 START_NEW_QUEST_OK
				//             分发表 0x963E38[371] = 0x95E49C -> call [edx+0x1DC]
				//             走的是接取链路，同样会建节点
				//   这两条都【不经过 0x5BCC00】，能对空管理器建出初始状态。
				//
				// 时机说明：361 是客户端 quest manager 建好后【自己发】的查询，
				//   与「是否走进主公园」无关，所以这不是 v80 那种「进某处才补登」。
				// ==========================================================
				List<TlQuestState> rows = db.QuestStates(session.AccountId ?? 0);
				byte[] body = NewQuestStateBody(rows);
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_NEW_QUEST_STATE_OK)
					.Bytes(body).Payload());
				int pushed = PushQuestSeeds(stream, link, rows);
				TlLog.Info("quest state 362 user=" + (session.AccountId ?? 0)
					+ " rows=" + rows.Count + " bytes=" + body.Length
					+ " seeds=" + pushed
					+ " body=" + BitConverter.ToString(body).Replace("-", ""));
				return;
			}
			if (op == (int)TlAgentPacket.GET_NEW_QUEST_ACCUMULABLE_POINT_REQ)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_NEW_QUEST_ACCUMULABLE_POINT_OK).U32(0).Payload());
				return;
			}
			for (int i = 0; i < EmptyU32Lists.Length; i += 2)
			{
				if (op == EmptyU32Lists[i])
				{
					Send(stream, link, new TlWriter(EmptyU32Lists[i + 1]).U32(0).Payload());
					return;
				}
			}
			if (op == (int)TlAgentPacket.GET_ACTIVE_FUNC_ITEM_REQ)
			{
				Send(stream, link, ActiveFuncItems(db, session));
				return;
			}
			for (int i = 0; i < ResultThenEmpty.Length; i += 2)
			{
				if (op == ResultThenEmpty[i])
				{
					Send(stream, link, new TlWriter(ResultThenEmpty[i + 1]).U32(0).U32(0).Payload());
					return;
				}
			}
			if (op == (int)TlAgentPacket.FARM_ENVELOPE_REQ)
			{
				HandleFarm(stream, link, db, session, remote, reader);
				return;
			}
			if (op == (int)TlAgentPacket.COMMUNITY_ENVELOPE)
			{
				HandleCommunity(stream, link, db, session, remote, reader);
				return;
			}
			if (op == (int)TlAgentPacket.SEND_SYSTEM_INFO)
			{
				List<string> fields = new List<string>();
				while (fields.Count < 9 && reader.Remaining >= 4)
				{
					fields.Add(reader.String());
				}
				TlLog.Info("system info " + string.Join(" | ", fields.ToArray()));
				return;
			}
			if (op == (int)TlAgentPacket.COURT_RESULT_REQ)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.COURT_RESULT).Bool(false).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.QUIZ_MODE_GET_CATEGORY_REQ)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.QUIZ_MODE_GET_CATEGORY).U8(1).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.IS_EXIST_CONFIRMATION_PASSWORD_REQ)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.IS_EXIST_CONFIRMATION_PASSWORD_OK).Bool(false).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.FAMILY_GET_FAMILY_INFO_REQ)
			{
				string nick = reader.Remaining >= 4 ? reader.String() : "";
				TlLog.Info("family info " + nick + " -> none");
				Send(stream, link, new TlWriter((int)TlAgentPacket.FAMILY_GET_FAMILY_INFO_FAILED).U16(0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.SHOP_REQUEST_CHECK_CASH_REQ)
			{
				int cash = session.AccountId != null ? db.GetCash(session.AccountId.Value) : 0;
				Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_REQUEST_CHECK_CASH_ACK).U32(0).U32(cash).U32(0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.START_NEW_QUEST_REQ)
			{
				int quest = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int userNum = session.AccountId ?? 0;
				int state = db.StartQuest(userNum, quest);
				if (state < 0)
				{
					// 372 is START_NEW_QUEST_FAILED: the client removes the row.
					// Only send it when the quest does not exist in essennewquest.
					Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_FAILED).U32(quest).Payload());
					TlLog.Warn("quest start rejected user=" + userNum + " quest=" + quest);
					return;
				}
				// ★ v136 -- 已完成的任务再收到 370 时，绝不能回 371。
				//
				// 371 (START_NEW_QUEST_OK) 在客户端 = 「这条任务刚被接取」，
				// 会把它置成 wire1 受注中，直接抹掉「完了」。
				// 实测日志（20261209_222735）：
				//     22:35:50.760  362 rows=3 quest1=wire4(完了)
				//     22:35:50.850  quest start stored quest=1 state=5
				// 客户端刚拿到「完了」，转头又来 370，我们回 371，
				// 于是界面被重置成受注中 —— 这就是「重登后状态被重置」。
				//
				// 已完成的处理：回 380 (COMPLETE_NEW_QUEST_OK)。
				// 0x5C71A0 onRecvCompleteNewQuestOK 是 find-or-INSERT，
				// 对已存在的行写入 internal 5（完了），不会降级。
				if (state == QuestPhase.Completed)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.COMPLETE_NEW_QUEST_OK)
						.U32((uint)quest).Payload());
					TlLog.Info("quest start ignored (already completed) user=" + userNum
						+ " quest=" + quest + " state=" + state);
					return;
				}
				// 371 = START_NEW_QUEST_OK（受注中/遂行中，正常接取路径）
				Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK).U32(quest).Payload());
				TlLog.Info("quest start stored user=" + userNum + " quest=" + quest + " state=" + state);
				return;
			}
			if (op == (int)TlAgentPacket.INDIVIDUAL_RECORD_GET_REQ)
			{
				int recordType = reader.Remaining > 0 ? reader.U8() : -1;
				if (recordType == 1)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.INDIVIDUAL_RECORD_GET_ACK).U8(recordType).U32(0).Payload());
				}
				else
				{
					TlLog.Info("individual records type " + recordType + " has no traced reply");
				}
				return;
			}
			if (op == (int)TlAgentPacket.CHALLENGE_UPDATE_GROUP_REQ || op == (int)TlAgentPacket.CHALLENGE_UPDATE_MISSION_REQ)
			{
				int count = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				TlLog.Info(Name(op) + " updates " + count);
				return;
			}
			if (op == (int)TlAgentPacket.ROOM_ENVELOPE)
			{
				HandleRoom(stream, link, db, session, remote, reader);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_291)
			{
				TlCharacter payer = Current(db, session);
				int money = payer != null ? payer.Money : 0;
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_291).U32(money).Payload());
				TlLog.Info("money notify " + money);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_74)
			{
				int flag = reader.Remaining > 0 ? reader.U8() : 0;
				TlLog.Info("character flag " + flag);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_39 || op == (int)TlAgentPacket.ITEM_CACHE_INVALIDATE)
			{
				TlLog.Info(Name(op) + " notify bytes=" + reader.Remaining);
				return;
			}
			if (op == (int)TlAgentPacket.CHANNEL_LIST_REQ)
			{
				int gameKind = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				TlWriter w = new TlWriter((int)TlAgentPacket.CHANNEL_LIST_ACK).U32(gameKind).U32(3);
				for (int n = 1; n <= 3; n++)
				{
					w.U32(0).U32(0).U32(n).U32(0).U32(0).U32(0);
				}
				Send(stream, link, w.Payload());
				// ==========================================================
				// v63 -- 在这里补推 myFarm。
				//
				// 农场窗口【只在自己的构造函数里】把 myFarm 拷进窗口副本：
				//   0x80507C  call 0x94fcd0
				//   0x805081  add  eax,0xA8D8        ; &myFarm
				//   0x805086  lea  edi,[esi+0x40]    ; 窗口副本
				//   0x80508C  call 0x59A510          ; 副本 = myFarm
				//   0x805091  cmp  [edi],ebx
				//   0x805093  jg   0x8051E5          ; 副本有 farmUnique -> 正常
				//            否则整窗进「无农场」状态：MSG_NO_KEEP_FARM、
				//            【マイファーム】【無料体験】、使用期限空白，
				//            按鈕直通 0x805AFF -> 0x805B47 -> FarmTicketBuy.gui
				//
				// 副本只在构造那一刻拷一次。而窗口是点 NPC 的瞬间构造的，
				// 客户端那时才发 op15/op12 —— 我们等回包再推 sub24 已经晚了。
				// 频道列表请求在大厅里每 5 秒来一次，在这里推就等于
				// 「窗口构造时 myFarm 必然是满的」。
				// ==========================================================
				PushMyFarm(stream, link, session, db);
				TlLog.Info("channel list kind " + gameKind + " -> 1,2,3");
				return;
			}
			if (op == (int)TlAgentPacket.UNK_376)
			{
				int quest = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				// v134：376 是客户端在「进行任务」阶段发来的条件检查，
				// 收到就把这条任务从 受注中(2) 推进到 遂行中(3)。
				if (quest > 0)
				{
					db.MarkQuestProgress(session.AccountId ?? 0, quest);
				}
				TlLog.Info("quest condition " + quest);
				// 377 answers the condition check. Do not fabricate accumulable
				// points here: 366 is the FAILED variant of that packet.
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_377).U32(quest).Payload());
				return;
			}
			if (op == 278)
			{
				// count, then one 24-byte record per item. Dword 0 is the item the client looks up.
				int count = reader.Remaining >= 4 ? (int)reader.U32() : -1;
				if (count < 1 || count > 8 || reader.Remaining < count * 24)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_BUY_PRODUCTS_TOGETHER_ACK).U32(1).Payload());
					TlLog.Info("shop buy rejected count=" + count + " bytes=" + reader.Remaining);
					return;
				}
				byte[][] rows = new byte[count][];
				int userNum = session.AccountId ?? 0;
				int money = 0;
				int cash = 0;
				bool paid = true;
				for (int i = 0; i < count; i++)
				{
					rows[i] = reader.Bytes(24);
					int ticket = BitConverter.ToInt32(rows[i], 0);
					int granted;
					int days;
					if (userNum <= 0 || ticket <= 0 || !db.TryBuy(userNum, ticket, out money, out cash, out granted, out days))
					{
						paid = false;
						TlLog.Info("shop buy item " + ticket + " refused");
						break;
					}
					byte[] id = BitConverter.GetBytes(granted);
					Buffer.BlockCopy(id, 0, rows[i], 0, 4);
					TlCatalogueItem wear = db.FindItem(granted);
					TlLog.Info("inventory committed source=shop user=" + userNum + " item=" + granted + " requested=" + ticket
					+ " days=" + days + " tr=" + money + " cash=" + cash);
					if (days > 0)
					{
						Send(stream, link, ItemRecord(261, wear, granted, ItemDeadline(session, days), false));
					}
				}
				if (!paid)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_BUY_PRODUCTS_TOGETHER_ACK).U32(1).Payload());
					return;
				}
				TlWriter w = new TlWriter((int)TlAgentPacket.SHOP_BUY_PRODUCTS_TOGETHER_ACK);
				w.U32(0).U32(count);
				for (int i = 0; i < count; i++)
				{
					w.Bytes(rows[i]);
				}
				w.U32(0).U8(0).U32(0);
				Send(stream, link, w.Payload());
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_291).U32(money).Payload());
				Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_REQUEST_CHECK_CASH_ACK).U32(0).U32(cash).U32(0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.SET_ON_OFF_ITEM_REQ)
			{
				int item = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				bool on = reader.Remaining > 0 && reader.U8() != 0;
				if (session.AccountId != null && item > 0)
				{
					db.SetItemWorn(session.AccountId.Value, item, on);
					Send(stream, link, ActiveFuncItems(db, session));
					SendUserItemAttrs(stream, link, db, session.AccountId.Value);
				}
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_41).U32(0).U32(item).U32(1).U32(0).Bool(on).Payload());
				TlLog.Info("wear item " + item + " on=" + (on ? 1 : 0));
				return;
			}
			if (op == 187)
			{
				int map = reader.Remaining >= 2 ? reader.U16() : 0;
				int price;
				int life;
				if (!db.TryMiniGameOffer(map, out price, out life))
				{
					TlLog.Info("minigame map " + map + " missing in tblminigameinfo");
					return;
				}
				// a6 is the TR price, a8 is the life the hit counter starts from. a3 stays 0 so the check uses TR.
				Send(stream, link, new TlWriter((int)TlAgentPacket.MINIGAME_GET_MAP_INFO_ACK)
					.U32(0).U16(map).Bool(false).U16(0).U16(0)
					.U32(price).U32(0).U32(life).U32(0).U32(0).U32(0).U32(0).Payload());
				TlLog.Info("minigame map " + map + " price " + price + " life " + life);
				return;
			}
			if (op == 195)
			{
				int id = reader.Remaining >= 2 ? reader.U16() : 0;
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_196).U32(0).U32(0).Payload());
				TlLog.Info("minigame info " + id);
				return;
			}
			if (op == 189)
			{
				int id = reader.Remaining >= 2 ? reader.U16() : 0;
				bool flag = reader.Remaining > 0 && reader.U8() != 0;
				int price;
				int life;
				if (!db.TryMiniGameOffer(id, out price, out life))
				{
					Send(stream, link, new TlWriter(190).U32(1).Payload());
					TlLog.Info("minigame start " + id + " missing in tblminigameinfo");
					return;
				}
				int money;
				if (session.AccountId == null || !db.TrySpendTr(session.AccountId.Value, price, out money))
				{
					Send(stream, link, new TlWriter(190).U32(1).Payload());
					TlLog.Info("minigame start " + id + " refused, need " + price + " TR");
					return;
				}
				// Result 0 is the start path: u16, u32, u32, u16. State 7 is already set when the client sends this.
				Send(stream, link, new TlWriter(190).U32(0).U16(id).U32(0).U32(0).U16(0).Payload());
				Send(stream, link, new TlWriter((int)TlAgentPacket.UNK_291).U32(money).Payload());
				session.MiniMap = id;
				TlLog.Info("minigame start " + id + " flag=" + (flag ? 1 : 0) + " price=" + price + " life=" + life + " tr=" + money);
				return;
			}
			if (op == 191)
			{
				TlLog.Info("minigame life tick");
				return;
			}
			if (op == 192)
			{
				int tier = reader.Remaining > 0 ? reader.U8() : 0;
				TlLog.Info("minigame score tier " + tier);
				return;
			}
			if (op == 193)
			{
				// Game over: elapsed ms, then the score at the life object. Result 0 plus three u32s opens the score screen.
				int elapsed = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int score = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int map = session.MiniMap;
				int best;
				session.MiniScores.TryGetValue(map, out best);
				if (score > best)
				{
					session.MiniScores[map] = score;
					best = score;
				}
				Send(stream, link, new TlWriter((int)TlAgentPacket.MINI_GAME_OVER_FAILED).U32(0).U32(best).U32(0).U32(score).Payload());
				TlLog.Info("minigame over map " + map + " score " + score + " best " + best + " ms " + elapsed);
				return;
			}
			if (op == (int)TlAgentPacket.MINIGAME_GET_RANK_REQ)
			{
				int board = reader.Remaining > 0 ? reader.U8() : 0;
				int id = reader.Remaining >= 2 ? reader.U16() : 0;
				TlCharacter me = Current(db, session);
				string name = me != null ? me.Nickname : "";
				int best;
				session.MiniScores.TryGetValue(id, out best);
				TlWriter rank = new TlWriter((int)TlAgentPacket.MINIGAME_GET_RANK_ACK).U32(0).U16(id).U32(0);
				if (name.Length > 0)
				{
					rank.U32(1).String(name).U32(best);
				}
				else
				{
					rank.U32(0);
				}
				rank.U32(0).U32(0);
				Send(stream, link, rank.Payload());
				TlLog.Info("minigame rank " + id + " board " + board + " score " + best);
				return;
			}
			if (op == 260)
			{
				int item = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				TlCatalogueItem desc = db.FindItem(item);
				int shown = desc != null && desc.GrantItemNum > 0 ? desc.GrantItemNum : item;
				TlCatalogueItem wear = db.FindItem(shown) ?? desc;
				int days = desc != null && desc.LeaseDays > 0 ? desc.LeaseDays : StarterLeaseDays;
				// Item metadata is queried on login and while evaluating quest conditions.
				// Do not treat a catalogue read as a grant or refresh ownership dates.
				Send(stream, link, ItemRecord(261, wear, shown, ItemDeadline(session, days), false));
				if (wear != null && (wear.FdPosition == 1040 || wear.FdPosition == 9999))
				{
					int owner = session.AccountId ?? 0;
					TlLog.Info("inventory lookup user=" + owner + " item=" + shown + " owned=" + db.OwnedItemCount(owner, shown)
						+ " extra=" + reader.PeekHex(16) + " (metadata only)");
				}
				else TlLog.Info("item record " + item + " -> " + shown);
				return;
			}
			if (op == 465)
			{
				int machine = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				session.CapsuleMachine = machine;
				Send(stream, link, CapsuleStock(db, machine));
				TlLog.Info("capsule machine " + machine + " prizes=" + db.CapsulePrizes(machine).Count);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_292)
			{
				int kind = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				string machineText = reader.Remaining >= 4 ? reader.String() : "";
				string slotText = reader.Remaining >= 4 ? reader.String() : "";
				if (reader.Remaining >= 4)
				{
					reader.String();
				}
				if (kind == 3 && reader.Remaining >= 4)
				{
					reader.String();
				}
				if (kind == 3)
				{
					int requested;
					int.TryParse(slotText, out requested);
					int userNum = session.AccountId ?? 0;
					TlMixResult mix = db.MixAlchemist(userNum, requested);
					if (!mix.Ok)
					{
						Send(stream, link, new TlWriter(314).U32(79).U8(mix.Reason).Payload());
						TlLog.Info("alchemist mix " + requested + " fail " + mix.Reason);
						return;
					}
					TlWriter mixed = new TlWriter(314).U32(0).U32(mix.ItemNum).U32(mix.Attrs.Count);
					foreach (KeyValuePair<int, int> row in mix.Attrs)
					{
						mixed.U16(row.Key).U32(row.Value);
					}
					Send(stream, link, mixed.Payload());
					TlLog.Info("inventory committed source=alchemy user=" + userNum + " item=" + mix.ItemNum + " recipe=" + requested + " attrs=" + mix.Attrs.Count);
					return;
				}
				int machine;
				int.TryParse(machineText, out machine);
				List<TlCapsulePrize> prizes = db.CapsulePrizes(machine);
				int slot;
				int.TryParse(slotText, out slot);
				TlCapsulePrize prize = null;
				foreach (TlCapsulePrize row in prizes)
				{
					if (row.Index == slot)
					{
						prize = row;
						break;
					}
				}
				if (prize == null && prizes.Count > 0)
				{
					prize = prizes[0];
				}
				int listed = prize != null ? prize.ItemNum : 0;
				TlCatalogueItem ticket = db.FindItem(listed);
				int days = ticket != null && ticket.LeaseDays > 0 ? ticket.LeaseDays : StarterLeaseDays;
				int stored = listed;
				if (session.AccountId != null && listed > 0)
				{
					stored = db.Grant(session.AccountId.Value, listed);
					TlLog.Info("inventory committed source=capsule user=" + session.AccountId.Value + " item=" + stored);
				}
				TlCatalogueItem wear = db.FindItem(stored);
				session.CapsuleItem = listed;
				session.CapsuleMachine = machine;
				if (listed > 0)
				{
					db.TakeCapsule(machine, listed);
				}
				TlCharacter wearer = Current(db, session);
				int closet = wear != null && wear.FdCharacter != 0 ? wear.FdCharacter : (wearer != null ? wearer.ModelId : 0);
				// 468's second dword is the item. 471 closes the machine, so it has to wait until the pop animation finishes.
				Send(stream, link, new TlWriter(468).U32(0).U32(listed).Payload());
				if (machine > 0)
				{
					Send(stream, link, CapsuleStock(db, machine));
				}
				if (stored > 0)
				{
					Send(stream, link, ItemRecord(261, wear, stored, ItemDeadline(session, days), false, closet));
				}
				TlLog.Info("capsule pull machine " + machineText + " item " + listed + " stored " + stored);
				return;
			}
			if (op == 470)
			{
				string who = reader.Remaining >= 4 ? reader.String() : "";
				string memo = reader.Remaining >= 4 ? reader.String() : "";
				int item = session.CapsuleItem;
				if (item > 0)
				{
					Send(stream, link, new TlWriter(471).Bool(false).U32(item).Payload());
					if (session.CapsuleMachine > 0)
					{
						Send(stream, link, CapsuleStock(db, session.CapsuleMachine));
					}
					TlCatalogueItem wear = db.FindItem(item);
					TlCharacter wearer = Current(db, session);
					int closet = wear != null && wear.FdCharacter != 0 ? wear.FdCharacter : (wearer != null ? wearer.ModelId : 0);
					int days = wear != null && wear.LeaseDays > 0 ? wear.LeaseDays : StarterLeaseDays;
					Send(stream, link, ItemRecord(261, wear, item, ItemDeadline(session, days), false, closet));
				}
				TlLog.Info("capsule receive " + who + " item " + item + " memo " + memo.Length);
				return;
			}
			if (op == (int)TlAgentPacket.GET_QUEST_INFO_EX_REQ)
			{
				// FROZEN v46 -- 这里不能永远回 U32(0)。童話書图标点亮的依据
				// 就是这份「已完成任务」列表；恒回 0 等于告诉客户端
				// 「你一个任务都没做完」，所以任务 100
				// 「テイルズブックの支給を受ける」永远不算完成，书也就永远灰色。
				// 格式：U32 count + count × 24 字节（6 dword/行），详见 QuestInfoBody。
				// 注意：343/344 是 24 字节行，与 361/362 的 16 字节行【不同】，
				// 反汇编依据见 QuestInfoBody 上方注释。
				int questOwner = session.AccountId ?? 0;
				List<TlQuestState> questRows = db.QuestStates(questOwner);
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_QUEST_INFO_EX_OK)
					.Bytes(QuestInfoBody(questRows)).Payload());
				// ★ v135：这里不再补推任何单任务包。
				// 状态由 361->362 的整表在 quest manager 建好后一次性交付
				// （见 GET_NEW_QUEST_STATE_REQ 分支），与玩家是否走进主公园无关。

				// Preserve the separate V68 TalesBook unlock path. Ordinary task
				// accepts and completions are processed by their own request handlers.
				int bookQuest = BookQuestNum;
				if (bookQuest > 0)
				{
					int acct = session.AccountId ?? 0;

					// FROZEN v51 -- 371+380 只在这个账号【第一次】完成时补发一次。
					//
					// ★ 为什么必须加这个闸门：
					//   371(START_NEW_QUEST_OK) / 380(COMPLETE_NEW_QUEST_OK) 会让
					//   客户端弹「テイルズブックの支給を受ける クエスト完了」。
					//   而 343(GET_QUEST_INFO_EX_REQ) 大约每 20 秒就被问一次，
					//   客户端登录时任务状态又是全新的，于是 v47..v50 的写法
					//   等价于「每次登录都重放一遍新手任务完成」，用户得反复点确认。
					//
					// ★ 判据用 DB 里已有的完成记录（v53 起是 tbluserquest，
					//   v46..v52 是 queststate.ini，迁移后已入库）：
					//   没记录 -> 发 371+380（弹一次）+ 落库
					//   有记录 -> 跳过 371+380。任务显示为「已完成」靠的是 344
					//             里那条 state=2 的记录（QuestInfoBody），不依赖 380。
					//
					// ★ 书图标点亮靠的是下面的 512，跟 371/380 无关，
					//   所以跳过 371/380 不会让图标变灰。
					bool firstTime = !CompletedQuestsOf(acct).Contains(bookQuest);
					if (firstTime)
					{
						Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK).U32((uint)bookQuest).Payload());
						Send(stream, link, new TlWriter((int)TlAgentPacket.COMPLETE_NEW_QUEST_OK).U32((uint)bookQuest).Payload());
						CompleteQuestOf(acct, bookQuest);
						TlLog.Info("quest book accept+complete " + bookQuest + " (first time, popup once)");
					}
					else
					{
						TlLog.Info("quest book already completed " + bookQuest + " (no popup)");
					}

					// FROZEN v50 -- 任务完成后发「综合奖励」，用奖励类型 800 点亮门禁位。
					// 原理见 BookUnlockFlag 常量上方那段反汇编注释。
					//
					// ★★ v50 修正：必须【每次登录都发】，不能一个账号只发一次 ★★
					//
					//   v48 用 bookstate.ini 做「每账号一次」的闸门，结果：
					//   第一次登录点亮 -> 退出 -> 重登又变灰，而且服务端再也不发。
					//   原因是那个门禁位活在【客户端进程内存】里（单例 0xCB0DC0
					//   的 +0xAA18），进程一退就清零，服务端侧没有任何东西能持久化它。
					//
					//   所以正确的粒度是「每条连接一次」：Session 对象是 Run() 里
					//   每 accept 一个连接就 new 一个，天然等价于「每次登录一次」。
					//   343 大约每 20 秒会被问一次，靠这个 flag 只发第一次。
					//   512 不会弹窗（奖励类型 800 在 UI 那侧没有可渲染项），
					//   所以每次登录静默补一次是完全无感的。
					//
					//   顺带解释「v48 时删 bookstate.ini 也没用」的原因：那份实现
					//   把已发放账号放在进程内静态集合里，只在启动时读一次文件；
					//   运行中删文件对内存无效，而且每次发放还会把文件重新写回。
					//   v50 已经把那套代码整段删掉，不再读写 bookstate.ini，
					//   文件留着也没影响，可以直接删。
					// 门禁位在客户端内存，重登会清零，所以每次登录都要静默补一次。
					// v52 起这个动作提前到「マイキャラクター」界面（myroom kind 5）就做了，
					// 这里只是兜底：万一某个登录路径没经过 kind 5，343 还能补上。
					SendBookUnlock(stream, link, session, "op343");
				}
				return;
			}
			if (op == (int)TlAgentPacket.ANNIVERSARY_OBJECT_VALUE_REQ)
			{
				int objectNum = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				Send(stream, link, new TlWriter((int)TlAgentPacket.ANNIVERSARY_OBJECT_VALUE_OK).U32(0).U32(0).Payload());
				TlLog.Info("anniversary object " + objectNum + " -> none");
				return;
			}
			if (op == (int)TlAgentPacket.MAKE_ROOM_REQ)
			{
				int gameKind;
				int maxUsers;
				string title;
				string password;
				bool team;
				bool tread;
				bool item;
				uint marker;
				uint special;
				try
				{
					gameKind = reader.U8();
					maxUsers = reader.U8();
					title = reader.String();
					password = reader.String();
					team = reader.U8() != 0;
					tread = reader.U8() != 0;
					item = reader.U8() != 0;
					marker = reader.U32();
					special = reader.U32();
				}
				catch (EndOfStreamException)
				{
					TlLog.Info("make room truncated");
					Send(stream, link, new TlWriter((int)TlAgentPacket.MAKE_ROOM_FAIL).U32(MakeRoomFailOther).Payload());
					return;
				}
				TlLog.Info("make room kind " + gameKind + " max " + maxUsers + " title " + title.Length + " password " + password.Length + " team " + (team ? 1 : 0) + " tread " + (tread ? 1 : 0) + " item " + (item ? 1 : 0) + " marker " + marker.ToString("X8") + " special " + special);
				if (reader.Remaining != 0 || session.AccountId == null || session.AccountId.Value <= 0 || maxUsers == 0 || marker != 0xFFFFFFFFu || special != 0 || gameKind < 0 || gameKind >= GameKindFarm)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.MAKE_ROOM_FAIL).U32(MakeRoomFailOther).Payload());
					TlLog.Info("make room rejected");
					return;
				}
				if (session.GameIndex != null)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.MAKE_ROOM_FAIL).U32(MakeRoomFailAlready).Payload());
					TlLog.Info("make room rejected already in room");
					return;
				}
				int roomId = session.AccountId.Value;
				TlCharacter me = Current(db, session);
				string name = me != null ? me.Nickname : "";
				byte[] card = NewRoomUser(roomId, name, me, 0, session.UdpBlock);
				GameRoom created = new GameRoom
				{
					Id = roomId,
					Kind = gameKind,
					Max = maxUsers,
					Title = title,
					Password = password,
					Team = team,
					Tread = tread,
					Item = item,
					Map = DefaultRaceMap
				};
				List<RoomNote> replaced = OpenRoom(roomId, created, card, name);
				session.GameIndex = 0;
				session.RoomId = roomId;
				MarkRoom(session, false);
				Send(stream, link, new TlWriter((int)TlAgentPacket.ROOM_USER_LIST_CLEAR).Payload());
				Send(stream, link, new TlWriter((int)TlAgentPacket.ROOM_USER_LIST).U32(0).Payload());
				Send(stream, link, EnterMadeRoom(gameKind, maxUsers, roomId, DefaultRaceMap, title, team, tread, item, 0));
				Send(stream, link, card);
				// Without this the client leaves the master flag clear, so a created room looks like a join.
				Send(stream, link, new TlWriter((int)TlAgentPacket.SET_MASTER).U8(0).Payload());
				if (team)
				{
					// The host starts on red. Without this 550 the team column of a
					// freshly created team room stays blank until a button is pressed.
					Send(stream, link, TeamNote(0, 1));
				}
				SendRoomNotes(replaced);
				TlLog.Info("room " + roomId + " created kind " + gameKind + " map " + DefaultRaceMap);
				return;
			}
			if (op == (int)TlAgentPacket.ENTER_CHANNEL_REQ)
			{
				// u32, u32, u32 gameKind, u8. Park is kind 47 and loads map 33.
				uint field0 = reader.Remaining >= 4 ? reader.U32() : 0;
				uint field1 = reader.Remaining >= 4 ? reader.U32() : 0;
				int kind = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int extra = reader.Remaining > 0 ? reader.U8() : 0;
				TlCharacter me = Current(db, session);
				int userNum = session.AccountId ?? 0;
				if (userNum > 0)
				{
					SendRoomNotes(TakeSeat(userNum));
				}
				int maxUsers = kind == ParkKind ? ParkMaxPlayers : FarmMaxPlayers;
				int map = kind == ParkKind ? ParkMap : 0;
				int sharedId = 900000 + kind;
				string title = kind == ParkKind ? "Park" : "Channel";
				JoinResult joined = EnterShared(session, me, sharedId, kind, maxUsers, map, title);
				if (joined.Fail != null)
				{
					Send(stream, link, joined.Fail);
					TlLog.Info("enter channel kind " + kind + " rejected");
					return;
				}
				MarkRoom(session, kind == ParkKind);
				foreach (byte[] pkt in joined.Self)
				{
					Send(stream, link, pkt);
				}
				SendRoomNotes(joined.Others);
				TlLog.Info("enter channel kind " + kind + " index " + (session.GameIndex ?? 0) + " map " + map + " fields " + field0 + "," + field1 + "," + extra);
				return;
			}
			if (op == (int)TlAgentPacket.GET_USER_ITEM_ATTR_REQ)
			{
				Send(stream, link, ActiveFuncItems(db, session));
				SendUserItemAttrs(stream, link, db, session.AccountId ?? 0);
				return;
			}
			if (op == (int)TlAgentPacket.LEAVE_ROOM_REQ)
			{
				int flag = reader.Remaining > 0 ? reader.U8() : -1;
				int index = session.GameIndex ?? 0;
				int userNum = session.AccountId ?? 0;
				// v41: remember the room before it is wiped -- the owner walking out
				// of their own farm has to shut the talking farm down.
				int wasRoom = session.RoomId;
				session.GameIndex = null;
				session.RoomId = 0;
				ClearRoom(session);
				Send(stream, link, new TlWriter((int)TlAgentPacket.WAIT_PLAYER_OUT).U8(index).Payload());
				if (userNum > 0)
				{
					SendRoomNotes(TakeSeat(userNum));
				}
				CloseChatFarmOnLeave(wasRoom, userNum);
				// v63 -- 出农场/出房间后立刻补推 myFarm：客户端回大厅后
				// 可能马上开农场窗口，而窗口只在构造时拷一次 myFarm。
				PushMyFarm(stream, link, session, db);
				TlLog.Info("leave room flag " + flag + " index " + index + " room " + wasRoom);
				return;
			}
			if (op == 157)
			{
				int territory = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				// Case 158: u32 count, then a flag. Count 0 and flag 0 skips the event rows.
				Send(stream, link, new TlWriter((int)TlAgentPacket.CHAOS_CHANNEL_GET_EVENT_INFO_OK).U32(0).Bool(false).Payload());
				TlLog.Info("chaos event info territory " + territory + " -> none");
				return;
			}
			if (op == (int)TlAgentPacket.COMPLETE_NEW_QUEST_REQ)
			{
				int quest = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int userNum = session.AccountId ?? 0;
				int previous = db.FinishAcceptedQuest(userNum, quest);
				if (previous < 0)
				{
					// 381 = COMPLETE_NEW_QUEST_FAILED. Never claim success for a
					// quest the client never accepted, or it will drop the row.
					Send(stream, link, new TlWriter((int)TlAgentPacket.COMPLETE_NEW_QUEST_FAILED).U32(quest).Payload());
					TlLog.Warn("quest completion without a stored accept user=" + userNum + " quest=" + quest);
					return;
				}
				// 380 = COMPLETE_NEW_QUEST_OK. Send it on duplicates too: the client
				// uses it to refresh the manager and repaint the book icon, and a
				// silent second completion leaves the UI stuck on "in progress".
				Send(stream, link, new TlWriter((int)TlAgentPacket.COMPLETE_NEW_QUEST_OK).U32(quest).Payload());
				// ★ v134 第 5 步：真实跃迁（接取->完成）时才下发奖励包 512。
				//   重复完成不再重复发，避免每次重登都弹「获得奖励」。
				bool jumped = previous != QuestPhase.Completed;
				if (jumped)
				{
					SendQuestReward(stream, link, session, quest);
				}
				TlLog.Info("quest completion user=" + userNum + " quest=" + quest
					+ " prevPhase=" + previous + " reward=" + (jumped ? "sent" : "skip"));
				return;
			}
			if (op == 85)
			{
				int code = reader.Remaining > 0 ? reader.U8() : -1;
				TlLog.Info("exit question " + code);
				return;
			}
			if (op == 282)
			{
				int page = reader.Remaining >= 2 ? reader.U16() : 1;
				int pageSize = reader.Remaining >= 2 ? reader.U16() : 5;
				List<TlGift> gifts = db.Gifts(session.AccountId ?? 0, page, pageSize);
				TlWriter box = new TlWriter(283).U32(0).U16(page).U16(pageSize).U16(gifts.Count);
				foreach (TlGift gift in gifts)
				{
					box.U32(gift.Id).String(gift.Sender).U32(db.GiftShownItem(gift.ItemNum)).U64(GiftDate(gift.SentAt)).String(gift.Memo);
				}
				Send(stream, link, box.Payload());
				TlLog.Info("gift box page " + page + " size " + pageSize + " -> " + gifts.Count);
				return;
			}
			if (op == (int)TlAgentPacket.SHOP_ACCEPT_GIFT_REQ)
			{
				int giftId = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int userNum = session.AccountId ?? 0;
				int stored = db.AcceptGift(userNum, giftId);
				if (stored <= 0)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_ACCEPT_GIFT_ACK).U32(1).Payload());
					TlLog.Info("gift accept " + giftId + " -> missing or invalid");
					return;
				}
				Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_ACCEPT_GIFT_ACK).U32(0).U32((uint)stored).Payload());
				TlCatalogueItem wear = db.FindItem(stored);
				TlCharacter wearer = Current(db, session);
				int closet = wear != null && wear.FdCharacter != 0 ? wear.FdCharacter : (wearer != null ? wearer.ModelId : 0);
				int days = wear != null && wear.LeaseDays > 0 ? wear.LeaseDays : StarterLeaseDays;
				Send(stream, link, ItemRecord(261, wear, stored, ItemDeadline(session, days), false, closet));
				TlLog.Info("inventory committed source=gift user=" + userNum + " item=" + stored + " gift=" + giftId);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_323)
			{
				int kind = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				Send(stream, link, new TlWriter((int)TlAgentPacket.DIVINATION_CHECK_FREE_FAILED).U32(0).U32(kind).Bool(true).Payload());
				TlLog.Info("fortune check kind " + kind + " -> free");
				return;
			}
			if (op == 325)
			{
				int kind = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int req = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				if (reader.Remaining >= 4)
				{
					reader.String();
				}
				int buffKind = kind >= 1 && kind <= 3 ? kind : 1;
				int item = FortuneItem(buffKind);
				uint limit = 15u * 60u * 1000u;
				ulong got = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
				TlWriter result = new TlWriter((int)TlAgentPacket.DIVINATION_RESULT_FAILED);
				result.U32(0).U32((uint)buffKind).U32(1);
				result.U32((uint)item).U32(limit).U64(got);
				result.U32(2);
				result.U16(61).U32(FloatBits(buffKind));
				result.U16(78).U32(FloatBits(buffKind));
				Send(stream, link, result.Payload());
				TlLog.Info("fortune result kind " + kind + " req " + req + " item " + item);
				return;
			}
			if (op == (int)TlAgentPacket.LICENSE_GET_LICENSE_MISSION_INFO_REQ)
			{
				if (reader.Remaining != 4)
				{
					TlLog.Info("license mission info truncated");
					return;
				}
				int type = (int)reader.U32();
				if (!db.HasLicense(type))
				{
					TlLog.Info("license mission info unknown type " + type);
					return;
				}
				int marked = SendLicenseClears(stream, link, db, session.AccountId ?? 0, type);
				TlLog.Info("license mission info type " + type + " -> " + marked);
				return;
			}
			if (op == (int)TlAgentPacket.LICENSE_START_GAME_REQ)
			{
				if (reader.Remaining != 8)
				{
					TlLog.Info("license start truncated");
					return;
				}
				int type = (int)reader.U32();
				int mission = (int)reader.U32();
				int result = db.HasLicenseMission(type, mission) ? 0 : LicenseStartFailed;
				if (result == 0)
				{
					session.LicenseType = type;
					session.LicenseMission = mission;
				}
				Send(stream, link, new TlWriter((int)TlAgentPacket.LICENSE_START_GAME_ACK).U32(result).Payload());
				TlLog.Info("license start type " + type + " mission " + mission + " -> " + result);
				return;
			}
			if (op == (int)TlAgentPacket.LICENSE_GOAL_IN_NORMAL_END_REQ)
			{
				if (reader.Remaining < 4)
				{
					TlLog.Info("license goal-in truncated");
					return;
				}
				int count = (int)reader.U32();
				if (count < 0 || reader.Remaining != count * 8)
				{
					TlLog.Info("license goal-in malformed");
					return;
				}
				int point = 0;
				for (int i = 0; i < count; i++)
				{
					int key = (int)reader.U32();
					int value = (int)reader.U32();
					if (value > point)
					{
						point = value;
					}
					TlLog.Info("license goal-in " + key + "=" + value);
				}
				int lic = session.LicenseType;
				int mission = session.LicenseMission;
				if (lic == 0 || session.AccountId == null || !db.HasLicenseMission(lic, mission))
				{
					TlLog.Info("license goal-in with no started mission");
					return;
				}
				db.SaveLicenseClear(session.AccountId.Value, lic, mission, point);
				// Result 0, then six scalars. The fourth must be 1 or 2 or the client
				// does not OR the license bit. Reward class 0 adds no money or exp.
				TlWriter done = new TlWriter((int)TlAgentPacket.LICENSE_GOAL_IN_NORMAL_END_ACK);
				done.U32(0).U32((uint)lic).U32((uint)mission).U32((uint)point).U32(1).U32(0).U32(0).U32(0);
				Send(stream, link, done.Payload());
				SendLicenseClears(stream, link, db, session.AccountId.Value, lic);
				TlLog.Info("license clear type " + lic + " mission " + mission + " point " + point);
				return;
			}
			if (op == (int)TlAgentPacket.TIMEATTACK_GET_MAP_INFO_REQ)
			{
				int map = reader.Remaining >= 2 ? reader.U16() : 0;
				List<KeyValuePair<string, int>> ranks = db.TimeAttackRanks(map);
				TlWriter board = new TlWriter((int)TlAgentPacket.TIMEATTACK_GET_MAP_INFO_ACK).U32(0).U16(0).U16(map).U8(ranks.Count);
				foreach (KeyValuePair<string, int> row in ranks)
				{
					board.String(row.Key).U32(row.Value);
				}
				Send(stream, link, board.Payload());
				TlLog.Info("time attack map " + map + " ranks " + ranks.Count);
				return;
			}
			if (op == (int)TlAgentPacket.TIMEATTACK_START_GAME_REQ)
			{
				int map = reader.Remaining >= 2 ? reader.U16() : 0;
				session.TimeAttackMap = map;
				Send(stream, link, new TlWriter((int)TlAgentPacket.TIMEATTACK_START_GAME_ACK).U32(0).U16(map).Payload());
				TlLog.Info("time attack start " + map);
				return;
			}
			if (op == (int)TlAgentPacket.UNK_399)
			{
				if (reader.Remaining != 4)
				{
					TlLog.Info("time attack finish truncated");
					return;
				}
				int lap = (int)reader.U32();
				int map = session.TimeAttackMap;
				TlCharacter me = Current(db, session);
				string name = me != null ? me.Nickname : "";
				if (session.AccountId != null && map > 0)
				{
					db.SaveTimeAttack(session.AccountId.Value, map, lap, name);
				}
				Send(stream, link, new TlWriter(400).Payload());
				TlLog.Info("time attack finish map " + map + " lap " + lap);
				return;
			}
			if (op == (int)TlAgentPacket.GET_USER_INFO_REQ)
			{
				string asked = "";
				if (reader.Remaining >= 4)
				{
					try
					{
						asked = reader.String();
					}
					catch (EndOfStreamException)
					{
						asked = "";
					}
				}
				byte[] info = UserInfo(db, session, asked);
				Send(stream, link, info);
				TlCharacter dbg = Current(db, session);
				TlLog.Info("user info '" + asked + "' self=" + (asked.Length == 0 ? 1 : 0)
					+ " me='" + (dbg != null ? dbg.Nickname : "?") + "'"
					+ " id=" + (dbg != null ? dbg.Id : 0)
					+ " resolved=" + (string.IsNullOrEmpty(asked) || (dbg != null
						&& string.Equals(asked, dbg.Nickname, StringComparison.OrdinalIgnoreCase)) ? "self" : "other")
					+ " len=" + info.Length + " hex=" + HexOf(info, 0, 120));
				return;
			}
			if (op == (int)TlAgentPacket.NOTIFY_MY_UDP_REQ)
			{
				if (reader.Remaining < 48)
				{
					TlLog.Info("udp report short bytes=" + reader.Remaining);
					return;
				}
				session.UdpBlock = reader.Bytes(48);
				TlLog.Info("udp report " + (session.AccountId ?? 0));
				return;
			}
			TlLog.Info("unhandled opcode " + op + " (" + Name(op) + ") bytes=" + reader.Remaining + " hex=" + Hex(reader));
		}

		private static void HandleFarm(NetworkStream stream, TlLink link, TlDb db, Session session, string remote, TlReader reader)
		{
			int b0 = reader.U8();
			int farmOp = b0 == 0xFF ? reader.U16() : b0;
			TlLog.Info("FARMREQ(333) op=" + farmOp + " rem=" + reader.Remaining
				+ " hex=" + reader.PeekHex(64));
			TlCharacter me = Current(db, session);
			string name = me != null ? me.Nickname : "";
			int farmId = session.AccountId ?? 0;
			if (farmOp == (int)TlFarmPacket.FARM_JOIN_ROOM_REQ)
			{
				uint unique = reader.U32();
				// The client sends a second word after the farm number. It is 0 for a
				// public farm; whatever the locked-farm dialog puts there lands here,
				// so log it before deciding how to verify it.
				uint joinExtra = reader.Remaining >= 4 ? reader.U32() : 0u;
				int wantFarm = unique > 0 ? (int)unique : farmId;
				if (wantFarm <= 0)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.ENTER_ROOM_ACK).U32(63).U8(1).Payload());
					return;
				}
				// unique == 0 means "my own farm"; anything else is a visit, so resolve
				// the owner row and use their nickname as the farm title.
				TlCharacter owner = wantFarm == farmId ? me : (db != null ? db.FindByUserNum(wantFarm) : null);
				if (owner == null)
				{
					TlLog.Info("farm join unknown farm " + wantFarm);
					Send(stream, link, new TlWriter((int)TlAgentPacket.ENTER_ROOM_ACK).U32(63).U8(1).Payload());
					return;
				}
				TlLog.Info("farm join req farm=" + wantFarm + " extra=" + joinExtra + " public=" + (FarmPublicOf(wantFarm) ? 1 : 0) + " self=" + (wantFarm == farmId ? 1 : 0));
				string ownerNick = string.IsNullOrEmpty(owner.Nickname) ? name : owner.Nickname;
				// The room title becomes the farm name shown in the farm HUD header.
				// Using the raw nickname made a renamed farm look like it had reverted
				// every time the player left and re-entered.
				string farmTitle = FarmNameOf(owner.Id, ownerNick);
				// FROZEN v44 -- 这里必须用 FarmNameOf，不能直接用 ownerNick：
				// 用昵称的话改名后离开再进就变回昵称（"别人的农场名不显示最后设置的"）。
				if (farmId > 0)
				{
					SendRoomNotes(TakeSeat(farmId));
				}
				// One room per farm owner. The old form mapped "my own farm" to the
				// constant 900000+GameKindFarm, so every player's farm collapsed into
				// the same room id: whoever logged in next landed on top of the
				// previous player ("多人登录会在农场聚集在一起"), and a visitor of
				// farm N got 900053+N while the owner sat in 900053, i.e. they were
				// never in the same room at all. Deriving the id from wantFarm for
				// both cases puts the owner and every visitor of that farm together
				// and keeps different farms apart.
				int farmRoom = 900000 + GameKindFarm + wantFarm;
				TlLog.Info("farm join title='" + farmTitle + "' owner='" + ownerNick
					+ "' ownerId=" + owner.Id + " room=" + farmRoom);
				JoinResult joined = EnterShared(session, me, farmRoom, GameKindFarm, FarmMaxPlayers, 0, farmTitle, wantFarm);
				if (joined.Fail != null)
				{
					Send(stream, link, joined.Fail);
					TlLog.Info("farm join rejected");
					return;
				}
				foreach (byte[] pkt in joined.Self)
				{
					Send(stream, link, pkt);
				}
				SendRoomNotes(joined.Others);
				// Refresh myFarm right after the room ack. The HUD header ("名前 /
				// 人数") and the lobby farm piece both read the global myFarm block
				// rather than the farm struct embedded in 127, so without this the
				// header kept showing whatever was there before the player entered.
				//
				// The last argument is "silent": false fires the client's "my farm
				// changed" notify (vtable +0x5F8), which the window renders as
				// FROZEN v122 -- 原来这里读 friendopt.ini farmjoinpopup。
				// 「ファームを作成するのに成功しました。」弹窗来自 FarmInfo 的
				// 非 silent 通知（vtable+0x5F8 = myFarm 已变更），进农场就会触发，
				// 并非真的创建了农场。两个值实测无差异，固化 silent=true：
				// 进农场静默，不再弹那个误导性的「创建成功」框。
				Send(stream, link, FarmInfo(wantFarm, farmTitle, true));
				// Replay the stored farm objects. The client rebuilds its item
				// list from op 30, so without this a purchase looked gone the
				// moment the server restarted even though farmitems.ini held it.
				if (FriendOpt("farmitems", "1") != "0")
				{
					List<int> stored = FarmItemsOf(wantFarm);
					if (stored.Count > 0)
					{
						Send(stream, link, FarmWrap(30, FarmItemListBody(stored)));
						TlLog.Info("farm items replay " + stored.Count + " row(s) for farm " + wantFarm);
					}
				}
				// v144 -- 摆设（地图物件）重播。进入任何人的农场都下发该农场
				// 已存下的 80 字节记录，这是「离开再进东西还在」和「访客能
				// 看到农场主摆设」的共同前提。
				// v145 -- 老数据（只有 fdItemDescNum 没有 fdRaw）先补坐标，
				// 并且必须 op38 + op39 成对发，否则客户端只收数据不重画。
				EnsureFarmMapRowsForFarm(wantFarm);
				List<byte[]> placedRows = FarmMapRowsOf(wantFarm);
				if (placedRows.Count > 0)
				{
					SendFarmMapSnapshot(stream, link, wantFarm, placedRows);
					TlLog.Info("farm objects replay " + placedRows.Count + " row(s) for farm " + wantFarm);
				}
				TlLog.Info("farm join index " + (session.GameIndex ?? 0));
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_ROOM_LIST_REQ || farmOp == (int)TlFarmPacket.FARM_ROOM_LIST_POLL)
			{
				// 12 = FARM_ROOM_LIST_POLL, 15 = FARM_ROOM_LIST_REQ, both answered by
				// 16 (the chat farm list). The client polls this every two seconds.
				//
				// The reply layout is a 0x90-byte row struct with roughly twenty
				// fields; the empty form is five zero words, which is what we used to
				// send. The problem is that an EMPTY list reply wipes the row the
				// client itself inserted when 725 succeeded (see the 725 wrapper at
				// 0x59EF40: it pushes the farm into the list UI directly). That is why
				// a freshly created chat farm never stayed in the list, and why the
				// "close chat room" button had nothing to close.
				//
				// Until the row layout is fully mapped, staying silent is the safe
				// move: the client keeps its own locally registered row. Flip
				// ReplyEmptyFarmList to true to restore the old behaviour.
				//
				// The poll is ALSO the only reliable moment to refresh myFarm for
				// the "park clown -> connect to farm -> my farm" path: the client
				// checks its LOCAL myFarm the instant the player clicks the row
				// (0x805086: cmp [farm+0x00],0 -> MSG_NO_KEEP_FARM -> buy-ticket
				// branch -> FarmTicketBuy.gui) and never asks the server at click
				// time. Without a push here myFarm stays empty in the lobby, so
				// the click always fell through to the ticket dialog. Sent with
				// silent=true so it only fills the struct and does not fire the
				// "my farm changed" notification every two seconds.
				// v40: the request body is NOT a tab index. Every poll in the
				// v39 session logged the same shape:
				//   12 rem=6 hex=00-00-00-00-0A-01  ..  -0A-07
				// i.e. u32(0) + u8 0x0A + u8 sequence counter. The leading u32
				// is 0 in all 127 polls (1 only occasionally in an older run),
				// so echoing it made us answer mode 0 forever and the chat
				// list was never filled at all. The poll asks for the chat
				// farm list, so answer mode 1 unconditionally.
				// FROZEN v42 -- 不要加回 tab 回显。这个 u32 恒 0，回显 = 永远 mode 0
				// = 聊天农场列表彻底空。
				int listTab = 1;
				int selfFarm = ResolveFarmId(0, session);
				if (selfFarm > 0)
				{
					Send(stream, link, FarmInfo(selfFarm, FarmNameOf(selfFarm, name), true));
				}
				// friendopt.ini:  farmlist=auto (default) answer every poll
				//                 farmlist=1            same, forced
				//                 farmlist=0            stay silent (pre-v36)
				//
				// The reply is now actually built: the row layout was read out of
				// the client reader at 0x94FDED and matches FarmListRow field for
				// field, so the chat-farm list has real data instead of being
				// left to the client's own 725 side effect. With no chat farm
				// open an EMPTY list is sent, which is also what makes the
				// "close chat farm" button work: after 724 talking=0 the next
				// poll clears the row instead of leaving a stale one behind.
				string listMode = FriendOpt("farmlist", "auto").Trim().ToLowerInvariant();
				if (listMode == "0")
				{
					TlLog.Info("farm list poll " + farmOp + " farm=" + selfFarm + " (silent)");
					return;
				}
				// Both tabs get the rows: mode 1 renders them straight into the
				// chat list (0x7FB7F0 -> 0x807C30), while mode 0 hands them to
				// vtable+0x3B0 with arg 0, which returns immediately, but the
				// merge loop at 0x95006E still copies row+0x24 -> entry+0x44
				// (map image) and row+0x34 -> entry+0x9C (capacity) into the
				// client's own my-farm entry. The rows are therefore harmless on
				// tab 0 and useful.
				//
				// v144 -- 聊天农场列表必须下发【全部】开启中的聊天农场，原来只回
				// 自己那一行：别的玩家建立聊天农场后，本机轮询永远拿不到对方那行，
				// 列表/顶栏状态不随之同步（双开实测：test2 建场后 test1 侧列表为空）。
				// 公开判定沿用参考实现的 PublicFarmList：非密码（public）才进列表，
				// 自己那行即使未公开也保留，保证建立者本人能看到自己的场。
				List<int> talkingFarms = new List<int>();
				List<int> knownFarms;
				lock (FarmStateLock)
				{
					knownFarms = new List<int>(FarmNames.Keys);
				}
				knownFarms.Sort();
				foreach (int fid in knownFarms)
				{
					if (fid > 0 && FarmTalkingOf(fid) && (FarmPublicOf(fid) || fid == selfFarm))
					{
						talkingFarms.Add(fid);
					}
				}
				if (talkingFarms.Count > 0)
				{
					TlWriter listBody = TlWriter.Bare(256 + talkingFarms.Count * 160);
					FarmListHeader(listBody, FarmListMode(listTab), talkingFarms.Count);
					foreach (int fid in talkingFarms)
					{
						FarmListRowFields(listBody, fid, db);
					}
					Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_16, listBody.Payload()));
					TlLog.Info("farm list poll " + farmOp + " tab=" + listTab + " farm=" + selfFarm
						+ " -> " + talkingFarms.Count + " row(s) [" + string.Join(",", talkingFarms.ConvertAll(v => v.ToString()).ToArray()) + "]");
					return;
				}
				Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_16, FarmListEmpty(listTab)));
				TlLog.Info("farm list poll " + farmOp + " tab=" + listTab + " farm=" + selfFarm + " -> empty");
				return;
			}
			if (farmOp == 29)
			{
				// FARM_PLACE_FARM_ITEM_REQ (client -> server): U32 count, then
				// count * U32 itemDescNum.  This is what the farm shop emits the
				// instant a purchase completes - the money is already gone by
				// then, which is why leaving the shop without an answer showed
				// 「購買をあきらめますか」: the client was still waiting.
				//
				// Reply is op 30, read at 0x9511A6:
				//   0x9511B2 vtbl+0xC u32  -> count
				//   0x9511FB vtbl+0xC 0x30 -> 48-byte item record, `count` times
				//   0x95122B [farmUI+0x684](vector) -> replace the farm item list
				// There is no result word - the count is the first field.
				//
				// The 48-byte record is seeded the way the client's own default
				// constructor (0x75F190) does it: five -1 words then zeros, with
				// the item description in the first slot.
				// FROZEN v98 -- 原 farmplace 键已固化：本 handler 无条件执行
				//   （写库 + 回 op30），friendopt.ini 不再读取。
				//   ★ 不能删这段：SetFarmItemsOf 是全服唯一的农场物品写库点，
				//     删掉后农场买的东西重登即丢（tbluserfarmitem 无写入）。
				int placeCount = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				List<int> placeIds = new List<int>();
				for (int i = 0; i < placeCount && reader.Remaining >= 4; i++)
				{
					placeIds.Add((int)reader.U32());
				}
				// v65 -- 追加，不是替换。
				//
				// 原注释说「请求带的是客户端现在持有的完整列表，所以直接替换」。
				// 实测日志否掉了这条：
				//   01:14:16 op=29 rem=8  01-00-00-00 73-06-00-00   -> 只带 1651
				//   01:29:07 op=29 rem=8  01-00-00-00 72-06-00-00   -> 只带 1650
				// 两次都是 count=1 且只含【刚买的那一件】，前一件不在包里。
				// 替换的话买第二件就把第一件抹了 —— 这就是「买东西不储存」。
				//
				// 改成「并集追加」对两种语义都安全：
				//   · 客户端只发新增 -> 正确累积
				//   · 客户端发全量   -> Contains 去重，不会翻倍
				List<int> merged = FarmItemsOf(farmId);
				for (int i = 0; i < placeIds.Count; i++)
				{
					int id = placeIds[i];
					if (id > 0 && !merged.Contains(id))
					{
						merged.Add(id);
					}
				}
				SetFarmItemsOf(farmId, merged);
				Send(stream, link, FarmWrap(30, FarmItemListBody(merged)));
				TlLog.Info("farm place -> op30 rows=" + merged.Count
					+ " ids=" + string.Join(",", merged.ConvertAll(v => v.ToString()).ToArray())
					+ " (added " + placeIds.Count + ")");
				// v145 -- op29 既可能是「买了就摆上」，也可能是「买进仓库」。
				// 无论哪种，只要这件道具还没有摆设记录，就立刻给它分配格子并
				// 下发快照 —— 否则玩家花完钱点完摆放，地图上什么都没有。
				// 注意顺序：必须在 SetFarmItemsOf 之后（它刚从 RemoveFarmItem
				// 路径里补回了 fdRaw，此时再补新道具的坐标才是完整的）。
				int farmForMap = ResolveFarmId(0, session);
				if (farmForMap <= 0)
				{
					farmForMap = farmId;
				}
				EnsureFarmMapRowsForFarm(farmForMap);
				List<byte[]> mapRows = FarmMapRowsOf(farmForMap);
				if (mapRows.Count > 0)
				{
					// v146 -- op29 是商店买 / 仓库取放，玩家此刻**不在摆地图**，
					// 这时主动发 op39 会让客户端重建农场地图 -> 跑 LOADING。
					// 只补 op38 数据（让本地向量与库一致），地图刷新交给
					// 客户端自己的 op34，或真正摆放时的 op94。
					SendFarmMapSnapshot(stream, link, farmForMap, mapRows, false);
					TlLog.Info("farm place snapshot farm=" + farmForMap + " rows=" + mapRows.Count
						+ " (op38 only)");
				}
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_GET_FARM_MAP_INFO_REQ)
			{
				// v144 -- 原来这里只回「空 op38 + FAILED op39」，访客进农场
				// 永远看不到农场主摆的东西。现在按 farmUnique 下发真实的
				// 80 字节摆设记录（op38），并给出成功形态的 op39。
				uint askedMap = reader.Remaining >= 4 ? reader.U32() : (uint)farmId;
				int mapFarm = askedMap > 0 ? (int)askedMap : farmId;
				EnsureFarmMapRowsForFarm(mapFarm);
				List<byte[]> placed = FarmMapRowsOf(mapFarm);
				SendFarmMapSnapshot(stream, link, mapFarm, placed);
				TlLog.Info("farm map info farm=" + mapFarm + " -> op38 " + placed.Count + " object row(s)");
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_GET_MY_FARM_POINT_REQ)
			{
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_MY_FARM_POINT_FAILED, TlWriter.Bare(12).U32(0).U32(0).Payload()));
				return;
			}
			if (farmOp == (int)TlFarmPacket.GET_FARM_ITEM_MSG_REQ)
			{
				Send(stream, link, FarmWrap((int)TlFarmPacket.GET_FARM_ITEM_MSG_OK, TlWriter.Bare(8).U32(0).Payload()));
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_GET_MY_FARM_INFO_REQ)
			{
				// ==========================================================
				// v56 -- 「进入我的农场」/ TalesBook 点选进入 一直报「过期」的
				//        真正原因：客户端会主动发 op 23 要自己的农场结构，
				//        我们从来没回过，只能靠 sub 18 那个信封硬塞。
				//
				// 客户端 334 子命令分派（实测，不是猜）：
				//   0x94FDAC  add eax,-3           ; sub - 3
				//   0x94FDAF  cmp eax,0x77         ; 0..119
				//   0x94FDB8  movzx edx,byte [eax+0x953054]   ; 字节翻译表
				//   0x94FDBF  jmp [edx*4 + 0x952F40]          ; 32 位跳转表
				// 字节表 0x953054[sub-3]：sub 16 -> idx 5，sub 18 -> idx 6，
				//                          sub 24 -> idx 9。
				//
				//   idx 9  = 0x95109E  sub 24 FARM_GET_MY_FARM_INFO_OK  ★正确
				//     U32 result   (0=成功；非 0 会再读一个 U32 走 +0x670 失败分支)
				//     Farm struct  -> 0x919970 **直接写进 myFarm(singleton+0xA8D8)**
				//     call vtable+0x66C（刷新我的农场）
				//     没有尾部 flag 字节
				//
				//   idx 6  = 0x950A71  sub 18 FARM_CREATE_FARM_FAILED（现在用的）
				//     U32 result
				//     Farm struct  -> 先解析到临时对象，再用 0x59A510 拷贝进 myFarm
				//     U8 flag      -> flag==0 触发 vtable+0x5F8
				//                      = 「ファームを作成するのに成功しました。」
				//
				// 两者最终都写 myFarm，但 sub 24 是协议上正确的那条，而且是
				// 客户端主动要的。op 23 以前直接掉进默认分支被丢弃，所以
				// myFarm 什么时候有值全看我们那两条不请自来的 sub 18 ——
				// 窗口创建时（0x80508C 把 myFarm 拷到窗口自己的 +0x40）
				// 一旦 myFarm 还是空的，farmUnique==0：
				//   0x805091  cmp [edi],ebx / jg 0x8051E5   ; 有农场才走正常分支
				//   -> 0x805AFF cmp ebx,1 / jne 0x805BAB   ; CheckFarmPeirod
				//   -> 0x805B47 call 0x804B10              ; 打开 FarmTicketBuy.gui
				// 这条分支**完全不看期限**，所以 v49/v55 改 +0x48 一点用都没有
				// —— 与用户实测「V49 无效」完全一致。
				// ==========================================================
				int myFarmId = ResolveFarmId(0, session);
				Send(stream, link, FarmInfo(myFarmId, FarmNameOf(myFarmId, name), true));
				TlLog.Info("farm my-info ack op23 -> sub24 farm=" + myFarmId);
				return;
			}
			if (farmOp == 21)
			{
				// v57 -- FARM_GET_FARM_INFO_REQ（别人的农场，TalesBook / 资料卡
				// 点选进入农场时发的）。以前完全没处理，客户端拿不到对方农场
				// 结构就沿用自己那份空的 -> 同样走到买券窗。
				//
				// 回包 sub 22 = FARM_GET_FARM_INFO_OK，解析点 0x950FF6 (idx 8)：
				//   U32 A        (原样回显请求里的 farmUnique)
				//   U32 result   (0=成功)
				//   Farm struct  -> 0x919970 解析到临时对象
				//   call vtable+0x664(A, &temp)   交给农场管理器（不动 myFarm）
				uint asked = reader.Remaining >= 4 ? reader.U32() : (uint)farmId;
				int want = (int)asked;
				if (want <= 0)
				{
					want = farmId;
				}
				string wantName = FarmNameOf(want, null);
				TlWriter b = TlWriter.Bare(80);
				b.U32(asked).U32(0);
				WriteFarm(b, want, wantName);
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_INFO_OK, b.Payload()));
				TlLog.Info("farm info ack op21 -> sub22 farm=" + want);
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_GET_FARM_ITEM_LIST_REQ)
			{
				// v38: this is the farm WAREHOUSE list, and we used to answer it
				// with BEGIN + ALL and zero rows, i.e. "you own nothing".
				// That is the "回到农场仓库没有半个东西" report.
				//
				// The client has a real handler for the middle packet: op 27
				// (0x951110) reads u32 count then count * 48-byte records and
				// hands the vector to farmWindow vtable+0x678, while op 30
				// (0x9511A6) hands its records to +0x684 -- two different lists.
				// So the warehouse is op 27, not op 30.
				//
				// ============================================================
				// ★★★ v68 -- 倉庫全空的**真正根因**，客户端字节码级证据 ★★★
				//
				// 三个槽的真实身份（虚表 .rdata 0xB1D6E0 逐项确认）：
				//   +0x674 = 0x59F3A0  onRecvFarmGetFarmItemListBegin   ← op26
				//   +0x678 = 0x59F3C0  onRecvFarmGetFarmItemListOK      ← op27
				//   +0x67C = 0x59F3F0  onRecvFarmGetFarmItemListAll     ← op28(A==0)
				//   +0x680 = 0x59F430  onRecvFarmGetFarmItemListFailed  ← op28(A!=0)
				//   +0x684 = 0x59F440  行合并 + 0x7FD5A0 刷新           ← op30
				// 之前把 +0x674 当成「空壳 BEGIN」，其实它是真正的 BEGIN。
				//
				// op26 -> 0x59F3A0 -> 0x760890 = clear()：
				//     [map+8] = 0     ; size 归零
				//     [map+0xC] = 0   ; ★ ready 归零
				// op27 -> 0x59F3C0 -> 0x763C80(0xC78734) + 0x762AA0：
				//     std::map<u64, 48B> 合并，键 = 行 +0x00/+0x04，size 变 N。
				// op28 -> 0x95124D 只读两个 u32：
				//     read U32 A
				//     if (A == 0) { read U32 B; call [vtable+0x67C](&B); }
				//     else        { read U32;   call [vtable+0x680](&u32); }
				// 而 0x59F3F0 -> 0x75F1C0 的全部内容就是：
				//     mov edx,[esp+4]      ; &B
				//     mov eax,[ecx+8]      ; map->size
				//     cmp eax,[edx]        ; size == B ?
				//     jne  ret
				//     mov byte [ecx+0xC],1 ; ★ 只有相等才置 ready
				//
				// 而**所有**取行函数一进门就检查这个 ready 字节：
				//   0x760720(map, u64 id) -> 返回行 +0x08 (ItemDescNum)，找不到 0
				//   0x760810(map, u64 id) -> 返回行 +0x18 (i64 到期)，找不到 0
				//     mov al,[esi+0xC] / test al,al / jne ok / xor eax,eax / ret
				//
				// 结论：op28 的第二个 u32 必须**等于客户端 map 里已累计的行数**。
				// 我们一直发 U32(0).U32(0)，B=0，而 map 里已经有 N 行，
				// N != 0 -> ready 永远是 0 -> 倉庫列表一格不画、农场地表一件不显示。
				// 这同时解释了为什么 op27 和 op30 两条完全不同的路都「全空」：
				// 它们读的是同一个 ready 闸门。
				// ============================================================
				int whFarm = ResolveFarmId(0, session);
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_ITEM_LIST_BEGIN, new byte[0]));
				List<int> owned = FarmItemsOf(whFarm);
				int sentRows;
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_ITEM_LIST_OK, FarmItemListBody(owned, out sentRows)));
				// ★ 整个农场协议里唯一必须精确的一个数字。
				//   客户端 0x59F3F0 -> 0x75F1C0 的全部逻辑就是
				//       if (map->size == 这个 u32)  map->ready = 1;
				//   而 0x760720 / 0x760810 在 ready == 0 时一律返回 0，
				//   于是倉庫一格不画、农场地表一件不显示。发 0 就是那个 bug。
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_ITEM_LIST_ALL,
					TlWriter.Bare(12).U32(0).U32(sentRows).Payload()));
				TlLog.Info("farm warehouse farm=" + whFarm + " rows=" + owned.Count + " sent=" + sentRows);
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_GET_FARM_ITEM_ATTR_LIST_REQ)
			{
				uint echo = reader.Remaining >= 4 ? reader.U32() : (uint)farmId;
				TlWriter body = TlWriter.Bare(16).U32(0).U32((int)echo).Bool(false).Bool(false).U32(0);
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_ITEM_ATTR_LIST_FAILED, body.Payload()));
				return;
			}
			if (farmOp == 34)
			{
				// FARM_RELOAD_FARM_MAP_INFO_REQ（客户端「进农场 / 重载地图」时发）。
				//
				// ★ 客户端三段式（实测 + 反汇编）：
				//   op35 = 0x9512B0 -> 0x5BD900  把 [esi+0xA970] 摆设向量 clear
				//   op38 = 0x9512C0               u32 count + count*80B 逐条 push_back
				//   op39 = 0x95131E               U32 result + U32 farmUnique + U32 mapType
				//                                 仅当 result==0 且 farmUnique==myFarm
				//                                 时写 [+0xA8DC] 并 vtable+0x688 交给渲染
				//
				// ★ v145 修正两处硬伤：
				//  (1) 以前 op39 发的是 **4 个** U32 且首字段是 farm 号（非 0）。
				//      客户端 0x951357 `cmp [esp+0x10],edi` 比较的正是第一个读到的
				//      dword，非 0 就直接 `jne 0x95139E` 走失败分支 —— 于是摆设
				//      一条都不渲染。这就是「其他玩家看不到农场主摆设」的直接原因。
				//      正确形态是 result 打头且为 0。
				//  (2) 不再发 op35。op35 的唯一作用就是清空向量，发了反而把客户端
				//      刚摆好的东西抹掉（`RELOAD` 语义里它只在「服务端确认要重置」
				//      时才该出现，我们这里是「下发当前状态」，不该清）。
				int id = reader.Remaining >= 4 ? (int)reader.U32() : farmId;
				int mapFarm = id > 0 ? id : farmId;
				// 老数据兜底：库里有道具但没有 fdRaw 的，现在补坐标。
				EnsureFarmMapRowsForFarm(mapFarm);
				List<byte[]> placed = FarmMapRowsOf(mapFarm);
				// v146 -- op34 是客户端自己发起的「重载地图」，它已经在重建场景，
				// 只补 op38 数据即可；再回 op39 会让它重复重建（LOADING 叠加）。
				SendFarmMapSnapshot(stream, link, mapFarm, placed, false);
				TlLog.Info("farm reload map farm=" + mapFarm + " -> op38 "
					+ placed.Count + " object row(s) (no op39: client already reloading)");
				return;
			}
			// op94 是「摆设提交」的请求（客户端写包器 0x938F80，内部 opcode 0x5E；
			// 唯一调用点 0x6619F8，body 只有 [edi+0x14] = itemDescNum）。
			//
			// v145 -- 这是**真正的摆放动作**，以前只是记日志 + 回 op38 原样，
			// 等于「玩家摆了个东西，服务端什么都不做」。现在：
			//   1) 服务端分配格子（tblgamefarmmodelinfo 的 CellWidth/Height，
			//      在 tblgamefarminfo 的 50x50 内做首次适配）
			//   2) 生成 80 字节记录并持久化到 tbluserfarmitem.fdRaw
			//   3) 三段式回给本人（op38 全量 + op39 result=0）
			//   4) 向同农场房间的其他玩家广播新快照 —— 「农场主摆完别人能看到」
			if (farmOp == 94)
			{
				int item = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int placeFarm = ResolveFarmId(0, session);
				if (placeFarm <= 0)
				{
					placeFarm = farmId;
				}
				List<byte[]> rows = FarmMapRowsOf(placeFarm);
				if (item > 0)
				{
					byte[] made = FarmPlaceOne(placeFarm, rows, item);
					if (made != null)
					{
						bool dup = false;
						for (int i = 0; i < rows.Count; i++)
						{
							if (ReferenceEquals(rows[i], made))
							{
								dup = true;
								break;
							}
						}
						if (!dup)
						{
							rows.Add(made);
						}
					}
					SetFarmMapRowsOf(placeFarm, rows);
				}
				SendFarmMapSnapshot(stream, link, placeFarm, rows);
				TlLog.Info("farm place submit op94 item=" + item + " farm=" + placeFarm
					+ " -> " + rows.Count + " object row(s)");
				// 广播给同一农场的其他玩家
				int selfNum = session.AccountId.HasValue ? session.AccountId.Value : 0;
				List<int> mates = RoomUsers(900000 + GameKindFarm + placeFarm);
				if (selfNum > 0)
				{
					mates.Remove(selfNum);
				}
				if (mates.Count > 0)
				{
					List<RoomNote> notes = new List<RoomNote>();
					byte[] snap = FarmMapRowsBody(rows);
					notes.AddRange(NotesFor(mates, FarmWrap((int)TlFarmPacket.UNK_38, snap)));
					notes.AddRange(NotesFor(mates, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_MAP_INFO_FAILED,
						FarmMapInfoBody(placeFarm))));
					SendRoomNotes(notes);
					TlLog.Info("farm place broadcast farm=" + placeFarm + " to "
						+ mates.Count + " player(s)");
				}
				return;
			}
			if (farmOp == 45)
			{
				int id = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				// Case 0x2E is two u32s. Result 0 calls the basic-set success handler.
				Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_46, TlWriter.Bare(12).U32(0).U32(0).Payload()));
				TlLog.Info("farm basic set " + id + " -> ok");
				return;
			}
			if (farmOp == 52)
			{
				// FARM_SEARCH_BY_NICK_NAME_REQ (client -> server): String nickname.
				// Reply FARM_SEARCH_BY_NICK_NAME_OK (53):
				//   U32 result (0 = found) + U32 uniqueNum + U8 isPublic.
				// The leading result word is mandatory. Client parse site 0x950ED1
				// reads 4 bytes and compares them to zero (0x950ED4) BEFORE reading
				// uniqueNum/isPublic; without it the client takes the unique number
				// as an error code and silently drops the result, which is exactly
				// the "press Enter, nothing happens" symptom.
				string nick = reader.Remaining >= 4 ? reader.String() : "";
				TlCharacter target = db != null ? db.FindByNickname(nick) : null;
				bool found = target != null && target.Id > 0;
				TlWriter body = TlWriter.Bare(16);
				body.U32(found ? 0 : 1);
				body.U32(found ? target.Id : 0);
				body.Bool(found && FarmPublicOf(target.Id));
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_SEARCH_BY_NICK_NAME_OK, body.Payload()));
				TlLog.Info("farm search nick '" + nick + "' -> " + (found ? target.Id.ToString() : "none"));
				return;
			}
			if (farmOp == 54)
			{
				// FARM_SEARCH_BY_USER_NUM_REQ (client -> server): U32 userNum.
				// Reply FARM_SEARCH_BY_USER_NUM_OK (55): same shape as 53.
				uint want = reader.Remaining >= 4 ? reader.U32() : 0u;
				TlCharacter byNum = db != null && want > 0 ? db.FindByUserNum((int)want) : null;
				bool ok = byNum != null && byNum.Id > 0;
				TlWriter body2 = TlWriter.Bare(16);
				body2.U32(ok ? 0 : 1);
				body2.U32(ok ? byNum.Id : 0);
				body2.Bool(ok && FarmPublicOf(byNum.Id));
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_SEARCH_BY_USER_NUM_OK, body2.Payload()));
				TlLog.Info("farm search usernum " + want + " -> " + (ok ? byNum.Id.ToString() : "none"));
				return;
			}
			if (farmOp == 100)
			{
				// FARM_USER_CARD_REQ (client -> server): U32 user number.
				//
				// This is what fires when the player clicks the farm master name
				// in the farm HUD header. Log evidence:
				//   FARMREQ(333) op=100 rem=4 hex=04-00-00-00
				//   unhandled farm opcode 100
				// and the client's own farm dispatcher maps 100 to the default
				// stub (index table 0x953054[97] = 0x44 -> jump table 0x952F40
				// entry 0x44 = 0x952EB4), so the client never expects to receive
				// op 100: it is a pure request and the answer is op 101.
				//
				// op 101 is parsed at 0x952740:
				//   0x952750 vtbl+0xC u32   -> result, must be 0 (else 0x9528B9)
				//   0x952780 0x919560 STR
				//   0x95278F 0x919560 STR
				//   0x9527A3 vtbl+0xC u32
				//   0x9527B5 vtbl+0xC u32
				//   0x9527C7 vtbl+0xC 0x22  -> 34 byte appearance
				//   0x9527D4 / 0x9527E3 STR STR
				//   0x9527F7 vtbl+0xC u32
				//   0x952809 vtbl+0xC 0x58  -> 88 byte game block
				// ... which is byte for byte the 111 body, so both share
				// UserInfoBody and cannot drift apart again.
				uint wantNum = reader.Remaining >= 4 ? reader.U32() : 0u;
				TlCharacter who = db != null && wantNum > 0 ? db.FindByUserNum((int)wantNum) : null;
				if (who == null && db != null && wantNum > 0)
				{
					// Visitors send the farm unique number rather than a user num.
					who = db.FindByUserNum(ResolveFarmId((int)wantNum, session));
				}
				if (who == null)
				{
					who = Current(db, session);
				}
				string whoNick = who != null && !string.IsNullOrEmpty(who.Nickname)
					? who.Nickname : NicknameOf(db, session.AccountId ?? 0);

				// FROZEN v121 -- 只回 111（一次 UI handoff），彻底移除 farmcard 开关。
				//
				// 实测日志（2026-12-05 18:23:53 起，用户每次点农场主）：
				//   FARMREQ(333) op=100 rem=4 hex=02-00-00-00
				//   SEND len=281 FF-4E-01-65...   (= 9153 op101)
				//   SEND len=274 6F-00-00-00...   (= 9153 op111)
				// 两个包各走一次 vtbl+0x12C handoff，但对象不同（字节码实证）：
				//   farm101 处理器 0x952740 @0x952897 -> [esi+0xA998]（农场 UI）
				//   op111  处理器 0x95515C @0x9552AB -> [esi+0xA994]（主 UI）
				// 两个不同对象 = 两次打开童话书 = 用户所见「拉两次书才看到农场主」。
				// 0x6E5120 构造的资料结构两条路径完全相同；用户实测 111 那条路
				// （点好友看资料卡）正确，因此只发 111：一次 handoff、一次书。
				//
				// 服务端本分支此前同时发 101 + 111（friendopt.ini farmcard=both），
				// 该键 v121 起删除；写进 ini 无效。
				Send(stream, link, UserInfo(db, session, whoNick));
				TlLog.Info("farm user card req=" + wantNum + " -> '" + whoNick
					+ "' id=" + (who != null ? who.Id : 0) + " via op111 only");
				return;
			}
			if (farmOp == 724)
			{
				// FARM_CHANGE_TALKING_MODE_REQ (724). Layout taken straight out of
				// the client's own writer, 0x935D00:
				//   write U8  0xFF + U16 0x0201        -> farm envelope 513
				//   write U8  0xFF + U16 0x02D4        -> op 724
				//   write U32 farmUnique               (935DE9 push 4 / 935DF4 store)
				//   write U8  talking                  (935DFB..935E1E:
				//          mov al,[arg1] / cmp al,0 / mov byte 1 / jne / mov byte 0)
				//   call 0x931A40(&farmInfo, writer)   -> U8 f0, U8 f4, U8 f5, STR name
				// 0x931A40 is the exact mirror of the 725 reader 0x9314C0, so the
				// three trailing bytes are farmInfo+0x00 / +0x04 / +0x05.
				//
				// Real captures (v39 session, rem=21):
				//   04-00-00-00 | 01 | 01 14 00 | 09 00 00 00 "0000test2"   create
				//   04-00-00-00 | 00 | 01 01 01 | 09 00 00 00 "0000test2"   close
				//   04-00-00-00 | 00 | 01 00 01 | 09 00 00 00 "0000test2"   close (2)
				// The OLD code read byte 5 as public and byte 6 as talking. Byte 6
				// is 0x01 in every single sample, so "talking" never went back to 0
				// and the chat farm could never be closed. Byte 5 is the flag.
				//
				// f4 carries the user-count the player picked (0x14 = 20 on create,
				// 0x01 / 0x00 on close where the dialog is no longer used), so it is
				// only accepted while it is a sane capacity. f5 is left alone: it is
				// 0 on create and 1 on close, i.e. NOT the farm's public/locked bit,
				// and overwriting the stored public flag with it made the farm
				// render with a padlock.
				// FROZEN v42 -- 字段顺序不能动：U32 farmId / U8 talking / U8 type /
				// U8 max / U8 tail / String。第 5 字节是 talking，第 6 字节恒 1。
				int talkFarm = ResolveFarmId(reader.Remaining >= 4 ? (int)reader.U32() : farmId, session);
				int talkingFlag = reader.Remaining >= 1 ? reader.U8() : 1;
				int typeByte = reader.Remaining >= 1 ? reader.U8() : 1;
				int maxByte = reader.Remaining >= 1 ? reader.U8() : 0;
				int tailByte = reader.Remaining >= 1 ? reader.U8() : 0;
				string talkTitle = reader.Remaining >= 4 ? reader.String() : name;
				int talkMax = FarmMaxOf(talkFarm);
				if (maxByte >= 2 && maxByte <= FarmMaxPlayers)
				{
					talkMax = maxByte;
				}
				if (!string.IsNullOrEmpty(talkTitle))
				{
					SetFarmNameOf(talkFarm, talkTitle);
				}
				SetFarmTalkingOf(talkFarm, talkingFlag != 0);
				SetFarmMaxOf(talkFarm, talkMax);
				Send(stream, link, FarmWrap((int)TlAgentPacket.FARM_CHANGE_TALKING_MODE,
					FarmTalkingModeBody(talkFarm, talkMax, talkingFlag != 0, talkTitle)));
				Send(stream, link, FarmInfo(talkFarm, talkTitle));
				// v144 -- 聊天农场开关必须同步给同农场房间里的所有人。
				// 原来只回操作者本人：双开实测「A 建聊天农场，B 侧顶栏状态
				// 与聊天农场列表都不变」。补一条房间内广播（725 + FarmInfo），
				// 与 CloseChatFarmOnLeave 的收尾广播同形。
				List<int> roomMates = RoomUsers(900000 + GameKindFarm + talkFarm);
				if (roomMates.Count > 0)
				{
					SendRoomNotes(NotesFor(roomMates, FarmWrap((int)TlAgentPacket.FARM_CHANGE_TALKING_MODE,
						FarmTalkingModeBody(talkFarm, talkMax, talkingFlag != 0, talkTitle))));
					SendRoomNotes(NotesFor(roomMates, FarmInfo(talkFarm, talkTitle, true)));
				}
				TlLog.Info("farm talking mode farm=" + talkFarm + " talking=" + talkingFlag
					+ " type=" + typeByte + " maxByte=" + maxByte + " tail=" + tailByte
					+ " -> max=" + talkMax + " public=" + (FarmPublicOf(talkFarm) ? 1 : 0)
					+ " title='" + talkTitle + "'");
				return;
			}
			TlLog.Info("unhandled farm opcode " + farmOp + " bytes=" + reader.Remaining + " hex=" + Hex(reader));
		}

		private static void HandleMyRoom(NetworkStream stream, TlLink link, TlDb db, Session session, string remote, TlReader reader)
		{
			int kind = reader.Remaining > 0 ? reader.U8() : -1;
			TlCharacter me = Current(db, session);
			if (kind == (int)TlMyRoomPacket.GET_CHARACTER_LIST_REQ)
			{
				// 角色列表 = BaseModelId + 角色物品 fdCharacter(201..205)。
				// fdCharacter 是角色「物品」的 id，不是模型 id。
				List<int> nums = new List<int>();
				if (me != null && me.BaseModelId > 0)
				{
					nums.Add(me.BaseModelId);
				}
				List<int> period = new List<int>();
				if (me != null)
				{
					foreach (TlItem it in me.Items)
					{
						if (it.FdCharacter >= 201 && it.FdCharacter <= 205 && !period.Contains(it.FdCharacter))
						{
							period.Add(it.FdCharacter);
						}
					}
				}
				period.Sort();
				foreach (int id in period)
				{
					if (!nums.Contains(id))
					{
						nums.Add(id);
					}
				}
				TlWriter body = TlWriter.Bare(16).U8(nums.Count);
				foreach (int n in nums)
				{
					body.U16(n);
				}
				Send(stream, link, MyRoomAck((int)TlMyRoomPacket.GET_CHARACTER_LIST_ACK, body.Payload()));
				TlLog.Info("myroom kind 0 -> character list " + string.Join(",", nums.ConvertAll(n => n.ToString()).ToArray()));
				return;
			}
			if (kind == 5)
			{
				int user = session.AccountId ?? 0;
				List<KeyValuePair<int, int>> cards = db.CardCounts(user);
				TlWriter cardsBody = TlWriter.Bare(8 + cards.Count * 8).U32((uint)cards.Count);
				foreach (KeyValuePair<int, int> card in cards)
				{
					cardsBody.U32((uint)card.Key).U32((uint)card.Value);
				}
				Send(stream, link, MyRoomAck(6, cardsBody.Payload()));
				TlLog.Info("myroom kind 5 -> cards " + cards.Count);
				// FROZEN v52 -- 「マイキャラクター」界面一出现就点亮童话书，
				// 不用等 343（那要再等 11 秒、等进大厅）。详见 SendBookUnlock 上方注释。
				SendBookUnlock(stream, link, session, "myroom5");
				return;
			}
			if (kind == (int)TlMyRoomPacket.TROPHY_LIST_REQ)
			{
				Send(stream, link, MyRoomAck((int)TlMyRoomPacket.TROPHY_LIST_ACK, TlWriter.Bare(8).U32(0).Payload()));
				return;
			}
			if (kind == (int)TlMyRoomPacket.GET_CHARACTER_INFO_REQ)
			{
				session.PendingSuit = null;
				int requested = reader.Remaining >= 2 ? reader.U16() : 0;
				int show = requested > 0 ? requested : (me != null ? me.ModelId : 0);
				byte[] look = me != null ? Appearance(me, show) : new byte[34];
				Send(stream, link, MyRoomAck((int)TlMyRoomPacket.GET_CHARACTER_INFO_ACK, look));
				TlLog.Info("myroom kind 8 character " + show);
				return;
			}
			if (kind == (int)TlMyRoomPacket.SAVE_CHARACTER_INFO_REQ)
			{
				session.PendingSuit = reader.Remaining >= 34 ? reader.Bytes(34) : null;
				Send(stream, link, MyRoomAck((int)TlMyRoomPacket.SAVE_CHARACTER_INFO_ACK, null));
				TlLog.Info("suit held bytes=" + (session.PendingSuit != null ? session.PendingSuit.Length : 0));
				return;
			}
			if (kind == (int)TlMyRoomPacket.SAVE_BASIC_CHARACTER_REQ)
			{
				int requested = reader.Remaining >= 2 ? reader.U16() : 0;
				if (requested > 0)
				{
					RememberModel(db, session, me, requested);
				}
				if (session.PendingSuit != null)
				{
					ApplySuit(db, session, me, session.PendingSuit);
					session.PendingSuit = null;
				}
				Send(stream, link, MyRoomAck((int)TlMyRoomPacket.SAVE_BASIC_CHARACTER_ACK, null));
				TlLog.Info("myroom kind 14 character " + requested);
				return;
			}
			TlLog.Info("myroom kind " + kind + " bytes=" + reader.Remaining);
		}

		private static byte[] MyRoomAck(int kind, byte[] data)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.MYROOM_ENVELOPE_ACK).U8(kind);
			if (data != null && data.Length > 0)
			{
				w.Bytes(data);
			}
			return w.Payload();
		}

		// ------------------------------------------------------------------
		// Community (opcode 87). Wire layouts below are copied field by field
		// from the reference server (AgentServer.Packet.Send.* and
		// CommunityHandle), which is the only place these were ever written
		// down. Two details there are easy to get wrong and both were wrong
		// here before:
		//
		//  1. Every community string is u32 byte-length + Big5 bytes. That is
		//     measured off the live client: ADD_FRIEND arrives as
		//       05 00 00 00 "test2"  01 00 00 00 " "  00 00
		//     The reference server's WriteAnsiFixed_intSize emits a two byte
		//     prefix instead, which is why copying it verbatim desyncs.
		//  2. The sub-opcode follows opcode 87 directly and may be one byte or
		//     a full i16. Rather than guess, latch the width from the client's
		//     own server-list request and reuse it for every reply.
		// ------------------------------------------------------------------
		private static volatile bool CommunityWideSub;

		private static void HandleCommunity(NetworkStream stream, TlLink link, TlDb db, Session session, string remote, TlReader reader)
		{
			int b0 = reader.U8();
			int sub;
			bool wide = CommunityWideSub;
			if (b0 == 0xFF)
			{
				sub = reader.U16();
			}
			else
			{
				sub = b0;
				if (sub == 0)
				{
					// sub 0 carries no fields, so the leftover bytes are the only
					// evidence of the sub-opcode width: 0 bytes -> u8, a single
					// 0x00 -> i16.
					if (reader.Remaining == 0)
					{
						wide = false;
						CommunityWideSub = false;
					}
					else if (reader.Remaining >= 1 && reader.PeekU8() == 0)
					{
						wide = true;
						CommunityWideSub = true;
					}
				}
				if (wide && reader.Remaining >= 1)
				{
					reader.U8();   // drop the i16 high byte of the sub-opcode
				}
			}
			TlLog.Info("COMMREQ(87) sub=" + sub + " wide=" + (wide ? 1 : 0)
				+ " rem=" + reader.Remaining + " hex=" + reader.PeekHex(80));

			if (sub == 0)
			{
				// GET_COMMUNITY_AGENT_SERVER_REQ -> ACK:
				//   u8 count | (u32 len + Big5 ip) | i32 port
				string host = string.IsNullOrEmpty(AdvertisedHost) ? "127.0.0.1" : AdvertisedHost;
				TlWriter list = TlWriter.Bare(64);
				list.U8(1);
				list.Ansi(host);
				list.U32(TlCommunityHost.Port);
				Send(stream, link, Community(1, list.Payload(), wide));
				TlLog.Info("community server advertised " + host + ":" + TlCommunityHost.Port);
				return;
			}

			if (sub == 2)
			{
				// ADD_FRIEND_REQ: u32 len + Big5 nick, u32 len + Big5 message, i16 group
				// ADD_FRIEND_ACK (3): u32 len + Big5 nick, i32 farmUnique, i16 group
				// ADD_FRIEND_FAIL_ACK (4): u32 len + Big5 nick, u8 0
				//
				// The client builds the roster entry from sub 3 itself, so the
				// relation is made mutual here and the same sub 3 is pushed over
				// the other player's live socket. That is what makes an added
				// friend show up immediately on both sides; a server-side queue
				// never reached the other client and left a pending row that
				// re-popped the request dialog on every login.
				string target = reader.Ansi();
				string message = reader.Ansi();
				int group = reader.Remaining >= 2 ? reader.U16() : 0;
				int me = session.AccountId ?? 0;
				string myNick = NicknameOf(db, me);
				TlCharacter other = (string.IsNullOrEmpty(target) || db == null)
					? null : db.FindByNickname(target);
				if (me <= 0 || target.Length == 0 || other == null || other.AccountId == me || myNick.Length == 0)
				{
					Send(stream, link, Community(4, TlWriter.Bare(32).Ansi(target).U8(0).Payload(), wide));
					TlLog.Info("community add friend rejected '" + target + "'");
					return;
				}

				// ===== v143 BUGFIX：拒绝重复申请 =====
				// 两种情况都必须挡掉：
				//   1) 已经是好友还申请人 -> 客户端会再插一行，出现重复；
				//   2) 已经有 pending 还反复申请 -> 也会叠加。
				if (FriendsOf(me).Contains(target))
				{
					Send(stream, link, Community(4, TlWriter.Bare(32).Ansi(target).U8(0).Payload(), wide));
					TlLog.Info("community add friend rejected '" + target + "': ALREADY FRIEND");
					return;
				}
				if (PendingOf(other.AccountId).Contains(myNick))
				{
					// 已申请过，补一条 sub3 让 A 侧仍显示待确认，但不重复建行。
					TlWriter dupAck = TlWriter.Bare(64);
					dupAck.Ansi(target).U32(0).U16((ushort)(group & 0xFFFF)).U64(0);
					Send(stream, link, Community(3, dupAck.Payload(), wide));
					TlLog.Info("community add friend duplicate '" + target
						+ "': already pending, ack only (no new row)");
					return;
				}
				// ===== v142 门禁修复：A 申请 -> B 待确认 -> B 受諾才成为好友 =====
				//
				// 旧行为（V137）：立刻 AddFriendOf 双向，双方直接是好友，
				// B 没有"接受/拒绝"的机会，A 也拿不到橘色【待确认】。
				//
				// 新行为：
				//   1) 只把 A 的名字写进 **B 的** pending 队列；
				//   2) 给 A 回 sub3（客户端 0x9499CD 据此把 B 标成待确认）；
				//   3) 不建立好友关系 —— 等 B 点【受諾】(sub8) 才建立；
				//   4) B 在线时推一条 sub6(status=4)，让 B 窗口立刻出现可操作行。
				AddPendingOf(other.AccountId, myNick, message);

				// ---- ADD_FRIEND_ACK (sub 3) ---> 申请人 A ----------------
				// 0x9499CD：0x9499EF 读 STR；0x9499FF u32；0x949A0D u16；
				//           0x949A18 0x91A8A0(+0x40,&nick) pending set 插入；
				//           0x949A2A 遍历 +0xA330(0xD0/行) 按名匹配后
				//           改 rec+0xC8/+0xCC/+0xCD（只改已存在行，不建行）。
				// 线格式：STR nick | u32 0 | i16 group | u64 0
				TlWriter addAck = TlWriter.Bare(64);
				addAck.Ansi(target).U32(0).U16((ushort)(group & 0xFFFF)).U64(0);
				Send(stream, link, Community(3, addAck.Payload(), wide));

				// A 侧要先有一条 target 的记录行，sub3 才改得到它。
				// 记录行只能由 sub6 建立；status=4 = 待确认。
				PushToUser(me, Community(6,
					FriendEntry(target, 4, FriendRowGroup()), false));

				// B 在线：同步一条 sub3 + sub6，让 B 立刻看到待确认项。
				if (StatusOfNick(target) == 1)
				{
					PushToUser(other.AccountId, Community(3, TlWriter.Bare(64)
						.Ansi(myNick).U32(0).U16((ushort)(group & 0xFFFF)).U64(0)
						.Payload(), false));
					PushToUser(other.AccountId, Community(6,
						FriendEntry(myNick, 4, FriendRowGroup()), false));
				}

				TlLog.Info("community friend request '" + myNick + "' -> '" + target
					+ "' PENDING at usernum " + other.AccountId + " msg='" + message + "'");
				return;
			}

			if (sub == 5)
			{
				// GET_FRIEND_LIST_ACCEPTED_REQ -> 6 (accepted) + 7 (waiting).
				// The client rebuilds the whole window from these two, so both
				// must always be sent, even when empty.
				SendFriendLists(stream, link, db, session, wide);
				return;
			}

			if (sub == 10)
			{
				// GET_FRIEND_LIST_IN_GROUP_REQ: u32 len + Big5 group name, u8 0
				// (log: sub=10 rem=5 hex=00-00-00-00-00 for the empty group).
				//
				// This sub-opcode does not exist in the reference enum, but the
				// client definitely sends it and it carries a group name, so it
				// is the per-group member query the 友達 tree issues right
				// before drawing a node.
				//
				// The answer must be sub 6 rows, NOT sub 11. sub 11 is
				// DECLINE_FRIEND_REQ (0x94A062): it updates rec+0xC8 / rec+0xC0
				// and then *sends a packet back* at 0x94A1CF, formatting a
				// message with the string at 0xB574C4. Feeding it as a member
				// row created records the tree never bound to a node, which is
				// why the group node stayed empty even though the roster cache
				// held the friend.
				string group = reader.Remaining >= 4 ? reader.Ansi() : "";
				// sub 6 alone did not put anything under the group node (log:
				// sub=10 rem=12 hex=07 "Friends" 00 -> "1 sub6 rows" and the
				// 友達 tab still drew nothing). sub 6 only fills the roster
				// cache at edi+0xA330; what a tab actually paints is the list
				// vector at edi+0xA35C, and the only opcode that fills it is
				// sub 39 (0x94AB17, mode 0 = clear then push_back one 0x24 byte
				// row per entry). So answer the group query with a sub 39 too.
				//
				// FROZEN v112 -- sub 10（客户端展开组节点）不再重播 sub 6 行：
				//   sub 6 在客户端缓存是无条件 push_back（0x949EB9），每次展开
				//   都发就会叠加同名行。好友缓存由 sub 5 的幂等重播负责（先
				//   sub12 清再 sub6 建），这里只发 sub 39 分组节点行。
				// FROZEN v115 -- grouplist 开关已固化删除（原 friendopt.ini
				//   grouplist=39|6|11|both）：v112 起四个取值走同一分支，
				//   开关已无行为差异，恒发 sub 39 分组节点行。
				TlWriter l = TlWriter.Bare(128);
				l.U8(0);                            // mode 0 = whole list
				l.U32(1);
				l.U16((ushort)(FriendRowGroupValue & 0xFFFF));
				l.U8(1);                            // flag=1 -> 允许挂叶子
				l.Ansi(FriendGroupName);
				Send(stream, link, Community(39, l.Payload(), wide));
				TlLog.Info("community group '" + group + "' -> node row");
				return;
			}

			if (sub == 8 || sub == 11 || sub == 14 || sub == 19 || sub == 26)
			{
				// ACCEPT(8) DECLINE(11) BLOCK(14) UNBLOCK(19) CANCEL(26)
				// Request body is always u32 len + Big5 nick.
				string target = reader.Ansi();
				int me = session.AccountId ?? 0;
				string myNick = NicknameOf(db, me);
				TlCharacter other = db != null ? db.FindByNickname(target) : null;
				int otherNum = other != null ? other.AccountId : 0;
				if (me > 0 && target.Length > 0)
				{
					if (sub == 8)
					{
						// v142 -- 受諾：pending 转正为双向好友。
						RemovePendingOf(me, target);
						AddFriendOf(me, target);
						if (otherNum > 0 && myNick.Length > 0)
						{
							AddFriendOf(otherNum, myNick);
						}
						SaveFriendState();
						TlLog.Info("community accept '" + target + "' -> mutual friends");
					}
					else if (sub == 11)
					{
						RemovePendingOf(me, target);
					}
					else if (sub == 14)
					{
						// v110 -- BLOCK：从好友名单移入遮断名单。遮断页签因此
						// 不会出现重复行（好友页与遮断页各一份），遮断行在
						// SendFriendLists 重播时以 blocked=true + status=0 下发。
						RemoveFriendOf(me, target);
						AddBlockOf(me, target);
					}
					else if (sub == 19)
					{
						RemoveBlockOf(me, target);
					}
					else if (sub == 26 && otherNum > 0 && myNick.Length > 0)
					{
						RemovePendingOf(otherNum, myNick);
					}
				}
				int ackSub;
				TlWriter body = TlWriter.Bare(48);
				if (sub == 8)
				{
					// sub 9 (0x94B09A) reads no fields at all.
					ackSub = 9;
					if (otherNum > 0 && myNick.Length > 0)
					{
						// v110 -- 接受者本人此刻必然在线，status=1（绿）。
						PushToUser(otherNum, Community(6, FriendEntry(myNick, 1, FriendRowGroup()), false));
					}
				}
				else
				{
					// DECLINE 12, BLOCK 15, UNBLOCK 18, CANCEL 27 - all nick only.
					ackSub = sub == 11 ? 12 : (sub == 14 ? 15 : (sub == 19 ? 18 : 27));
					body.Ansi(target);
				}
				Send(stream, link, Community(ackSub, body.Payload(), wide));
				TlLog.Info("community friend op " + sub + " '" + target + "' -> ack " + ackSub);
				SendFriendLists(stream, link, db, session, wide);
				return;
			}

			if (sub == 20)
			{
				// DELETE_FRIEND_REQ -> 21 ACK (nick only), 22 FAIL (nick + i16 err)
				string target = reader.Ansi();
				int me = session.AccountId ?? 0;
				if (me > 0 && target.Length > 0)
				{
					RemoveFriendOf(me, target);
					TlCharacter other = db != null ? db.FindByNickname(target) : null;
					if (other != null)
					{
						RemoveFriendOf(other.AccountId, NicknameOf(db, me));
					}
				}
				Send(stream, link, Community(21, TlWriter.Bare(40).Ansi(target).Payload(), wide));
				TlLog.Info("community delete friend '" + target + "'");
				SendFriendLists(stream, link, db, session, wide);
				return;
			}

			if (sub == 29)
			{
				// ===== v142：sub29 绝不带名字下发 =====
				//
				// 实测 0x94A911（sub29 handler）：
				//   0x94A928  [esp+0xA2D0] = 0x1A   ; 期望一个 STR
				//   0x94A933  call 0x919560         ; 读名字
				//   0x94A938  mov ecx,[edi+0xA998]  ; UI 对象
				//   0x94A948  call [edx+0xA1C]      ; vtbl+0xA1C = 0x5A2E60
				// 而 0x5A2E60 内部的串是 0xB1B428 = "community_cancelAddFriendFailed"
				// 也就是：收到名字 -> 显示「取消加好友失败」。
				// 服务端若在这里下发名字，UI 就会出现一条**无意义的提示行**
				// （名字为空时即表现为"空白邀请"）。
				//
				// 另外：客户端登录序列实测不含 sub29，本分支正常不会被走到。
				// 保持静默，pending 的展示走 SendFriendLists 的 sub6 记录行。
				TlLog.Info("community sub29 -> no reply (name would trigger cancelAddFriendFailed)");
				return;
			}

			if (sub == 31)
			{
				// GET_FRIEND_GROUP_REQ. The client sends it with NO body at all
				// (log: sub=31 rem=0), so it is a plain "give me the groups".
				SendFriendGroup(stream, link, wide);
				return;
			}

			if (sub == 34)
			{
				// GROUP_MOVE_MEMBER_REQ: i16 group, u32 len + Big5 nick -> 35 ACK: u8 0
				Send(stream, link, Community(35, TlWriter.Bare(4).U8(0).Payload(), wide));
				TlLog.Info("community group move member");
				return;
			}

			if (sub == 38)
			{
				// COMMUNITY_38_REQ -> COMMUNITY_38_ACK (39).
				//
				// 0x94AB17 (sub 39) is the list model builder:
				//   0x94AB22 vtbl+0xC u8   -> mode   (0..3, jump table 0x94B194)
				//   0x94AB30 vtbl+0xC u32  -> count
				//   mode 0 (0x94AB5F):
				//     ecx = edi+0xA35C ; call 0x70E030   ; CLEAR the vector
				//     loop count times:
				//       u16            (raw 2 bytes)
				//       BOOL           (0x919540, one byte)
				//       STR            (0x919560)
				//       0x945BF0(edi+0xA35C, &row)       ; push_back, stride 0x24
				//   modes 1..3 (0x94ABCC / 0x94AC4F / 0x94ACDA):
				//     same three fields, but each row is looked up in the map at
				//     edi+0xA360 and only applied when it already exists -
				//     otherwise the client formats 0xB57498 / 0xB5746C.
				//
				// So mode 0 is the only "here is the whole list" call, and it
				// wipes the vector first. The old reply was `u8 mode | u32 0`,
				// i.e. an unconditional clear with nothing put back, which is
				// exactly why both tabs stayed blank and the block tab looked
				// truncated: its root node survived but the rows were erased.
				int mode = reader.Remaining > 0 ? reader.U8() : 0;
				// mode 0 turned out to be the 遮断 (blocked) list, not the friend
				// list: with rows in it the client drew them under the 遮断 tab,
				// and clicking one sent a request the server does not answer,
				// which left the row nameless and forced a relog. Nothing is
				// blocked on this server, so mode 0 must stay empty.
				//
				// STRUCTURE (corrected in v20). edi+0xA35C / +0xA360 / +0xA364
				// are begin / end / cap of ONE std::vector - 0x94F3B8 in the
				// destructor chain frees them in order, so 0xA360 is NOT a map.
				// Rows are 0x24 bytes: { u16 key; std::string name; bool flag }.
				//   mode 0 (0x94AB5F): 0x70E030 CLEARS the vector, then loops
				//                      `count` times reading one row each.
				//   mode 1..3 (0x94ABCC / 0x94AC4F / 0x94ACDA): reads exactly
				//                      ONE row, no loop at all, then calls
				//                      0x931A10 over the vector to dedupe and
				//                      push_back only when it is not present
				//                      (cmp ecx,esi / jne -> 0xB57498 "dup").
				// Sending `count = N` with N rows to mode 1 therefore left N-1
				// rows unread, and the row key 0 put the friend at the TOP of
				// the tree, which is why it rendered as if it were a group.
				//
				// FROZEN v115 -- listrows 开关已固化删除（原 friendopt.ini
				//   listrows=empty|friend|all）：
				//   - v110 修复后 mode 0 是「给我整张好友表」的请求，恒发
				//     分组节点行，「empty」分支（回空表 → 好友清单空）已删；
				//   - 「all」（遮断页也塞好友行）是实验分支，已删；
				//   - 展开/折叠 echo（mode 1..3 原样回显节点行）是正式行为，保留。
				// When the player expands/collapses a node the client echoes the
				// node back: u8 mode | u16 key | u8 flag | STR name
				// live log: sub=38 rem=13 hex=02-00-00-01-05-00-00-00 "test2"
				int echoKey = -1;
				int echoFlag = 0;
				string echoName = "";
				if (reader.Remaining >= 3)
				{
					echoKey = reader.U16();
					if (reader.Remaining >= 1)
					{
						echoFlag = reader.U8() & 0xFF;   // new expanded state
					}
					if (reader.Remaining >= 4)
					{
						try
						{
							echoName = reader.Ansi();
						}
						catch (EndOfStreamException)
						{
							echoName = "";
						}
					}
				}
				int rowGroup = FriendRowGroupValue;
				List<string> rows = FriendsOf(session.AccountId ?? 0);
				if (echoKey >= 0)
				{
					TlLog.Info("community list mode " + mode + " echo key=" + echoKey
						+ " flag=" + echoFlag + " name='" + echoName + "'");
				}
				//
				// FROZEN v111 -- 0x719560 CTRMessengerMainUI::processUserInfo,
				// 彻底反汇编后的最终结论（2026-12-05 12:20）：
				//
				//   友達 tab（[ebx+0x470]==0）的树节点 = 0xA35C 显示列表的每一行
				//   { u16 key; string name; bool flag }（0x719711 起逐行拷贝成节点）。
				//   好友叶子（0x719A50 循环）挂载条件，三个都必须成立：
				//     1. rec+0xA8（sub6 的 group 字段）== 当前节点的 key（0x719A89）
				//     2. rec+0xCC == 0（非遮断，0x719A92）
				//     3. rec+0xCD == 0（0x719A9C）
				//   且节点行 flag==0 时直接跳过叶子挂载（0x719A2A）→ flag 必须为 1。
				//   遮断 tab（tab==3，0x719CB5 起）平铺所有 rec+0xCC!=0 的名册行，
				//   不看节点结构 → 「遮断全灰无分组」自动成立。
				//
				//   所以 sub 39 mode 0 的正确内容是【分组节点行】，绝不能放好友名
				//   （好友名进了节点列表就是「好友变成分组」的根因）：
				//     一行 { key=FriendRowGroup(), flag=1, name=gname1 }
				//   sub 6 的 group 字段必须等于同一个 key，好友才能挂上去。
				if (mode == 0)
				{
					// mode 0 is the only branch that consumes `count` rows, and it
					// clears the vector first (0x70E030) - whatever we send here
					// IS the whole node list.
					TlWriter node = TlWriter.Bare(128);
					node.U8(0).U32(1);
					node.U16((ushort)(rowGroup & 0xFFFF));
					node.U8(1);                        // flag=1 -> 叶子才会挂载
					node.Ansi(FriendGroupName);
					Send(stream, link, Community(39, node.Payload(), wide));
					TlLog.Info("community list mode 0 -> 1 group node key=" + rowGroup
						+ " name='" + FriendGroupName + "' (friends=" + rows.Count + ")");
					return;
				}
				if (echoKey >= 0)
				{
					// modes 1..3 read exactly ONE node row: expand/collapse echo.
					// Echo it back verbatim so the client's own node survives the
					// dedupe push (0x931A10) with its new flag.
					TlWriter one = TlWriter.Bare(128);
					one.U8(mode).U32(1);
					one.U16((ushort)(echoKey & 0xFFFF));
					one.U8(echoFlag & 0xFF);
					one.Ansi(echoName.Length > 0 ? echoName : FriendGroupName);
					Send(stream, link, Community(39, one.Payload(), wide));
					TlLog.Info("community list mode " + mode + " -> echo node key="
						+ echoKey + " flag=" + echoFlag + " name='" + echoName + "'");
					return;
				}
				// no echo payload -> a clean, empty list for this mode.
				TlWriter blank = TlWriter.Bare(16);
				blank.U8(mode).U32(0);
				Send(stream, link, Community(39, blank.Payload(), wide));
				TlLog.Info("community list mode " + mode + " -> empty");
				return;
			}

			if (sub == 44)
			{
				// MODIFY_MEMO_REQ: nick, memo -> 45 ACK: i32 0, nick, memo
				string nick = reader.Ansi();
				string memo = reader.Ansi();
				TlWriter m = TlWriter.Bare(48);
				m.I32(0).Ansi(nick).Ansi(memo);
				Send(stream, link, Community(45, m.Payload(), wide));
				TlLog.Info("community memo '" + nick + "' = '" + memo + "'");
				return;
			}

			if (sub == 45)
			{
				// ===== v142 BUGFIX：空白好友邀请 =====
				//
				// 实测分发表（tl 客户端）：
				//   0x94964F  cmp eax,0x2F        ; sub-1 范围 0..47
				//   0x949658  movzx edx,[eax+0x94B14C]   ; sub -> idx
				//   0x94965F  jmp [edx*4+0x94B0CC]       ; idx -> handler
				//   0x94B14C[45] = 0x1F  ->  sub 46 命中 idx31 = 0x94B0A1
				//   0x94B0A1 是**函数清理/返回**（pop edi/esi, ret 4），
				//   它不消费任何包体字节。
				//
				// 后果：服务端回一条 sub46（体里塞 " "），客户端走到
				// 0x94B0A1 直接返回，**包里那 5 个字节（u32 len + " "）
				// 留在接收缓冲区里没有消费**，下一次分帧就从错位处开始，
				// 于是好友窗口解析出一条名字为空的申请行 —— 每次登录必现，
				// 且与玩家数据无关（干净账号同样出现）。
				//
				// 同表还证明：sub 30 / 46 / 48 全部是 IGNORE。
				// 因此 correct 做法是：这些"应答"一律**不回**。
				TlLog.Info("community sub45 -> no reply (client ignores 46; replying desyncs stream)");
				return;
			}

			if (sub == 47)
			{
				// sub47 是登录收尾请求。客户端 0x94AF7F 先清 +0xA34C 再按名字
				// 重填。分发表 0x94B14C[47] = 0x1E -> idx30 -> 0x94AF7F，
				// 而 sub48 是 IGNORE：回 48 同样会污染流。静默。
				TlLog.Info("community sub47 -> no reply (48 is IGNORE)");
				return;
			}

			if (sub == 46)
			{
				// sub46 本身也是 IGNORE；客户端正常流程不会发它。
				TlLog.Info("community sub46 (ignore, no reply)");
				return;
			}

			TlLog.Info("community sub " + sub + " unhandled bytes=" + reader.Remaining
				+ " hex=" + reader.PeekHex(48));
		}

		/// <summary>
		/// FROZEN v115 -- 好友窗口（友達页签）参数固化（2026-12-05 用户实测通过）。
		///
		/// 原 friendopt.ini「一、好友窗口 / 社区」一节的 7 个实验键
		/// （group / listrows / rowgroup / rowflag / grouplist / gname1 / gname2）
		/// 已从 ini 删除，实测值写死如下；往 ini 里再写这些键 100% 无效。
		/// </summary>
		private const int FriendRowGroupValue = 1;        // sub 39 行 key = sub 6 rec+0xA8：
		                                                  // 0 会把好友画成顶层「分组」（v110 根因），
		                                                  // 1 挂在 sub 32 建的 Friends 节点下（0x719A89）
		private const string FriendGroupName = "Friends"; // sub 32 组名（0x94A017 读第一串）
		private const string FriendGroupParent = "";      // sub 32 父组名（空 = 根节点，0x94A026）

		/// <summary>
		/// Runtime-tunable knobs, read straight out of friendopt.ini on every
		/// use so a value can be changed and the window reopened without
		/// restarting the server. Friend-window keys are FROZEN v115 (see the
		/// constants above) and are no longer read from the ini.
		/// </summary>
		private static string FriendOpt(string key, string fallback)
		{
			try
			{
				if (File.Exists("friendopt.ini"))
				{
					foreach (string raw in File.ReadAllLines("friendopt.ini"))
					{
						string line = raw.Trim();
						if (line.Length == 0 || line[0] == '#' || line[0] == ';')
						{
							continue;
						}
						int eq = line.IndexOf('=');
						if (eq <= 0)
						{
							continue;
						}
						if (string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
						{
							return line.Substring(eq + 1).Trim();
						}
					}
				}
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
			return fallback;
		}

		// FROZEN v115 -- 原来这里级联读 friendopt.ini 的 rowgroup / group 两个
		//   实验键。实测固化值 = 1（见上方 FriendRowGroupValue 注释）。
		private static int FriendRowGroup()
		{
			return FriendRowGroupValue;
		}

		// FROZEN v115 -- FriendRowFlag() 已删除：v111 把 sub 39 行的 flag
		//   写死为 1（节点 flag==0 时客户端直接跳过叶子挂载，0x719A2A），
		//   该函数自 v111 起零调用点，属实验残留。

		private static string NicknameOf(TlDb db, int userNum)
		{
			if (db == null || userNum <= 0)
			{
				return "";
			}
			TlCharacter me = db.FindByUserNum(userNum);
			return me != null && me.Nickname != null ? me.Nickname : "";
		}

		/// <summary>
		/// One roster entry, byte for byte as sub 6 (0x949D95) consumes it.
		///
		/// The record the client builds is 0xD0 bytes and lives at esp+0x104
		/// for the duration of the handler; the parse fills it like this:
		///
		///   0x949DB6  0x919560  STR        -> rec+0x00  nickname
		///   0x949DC5  0x919540  BOOL       -> rec+0xCC  BLOCKED flag
		///   0x949DD4  0x919540  BOOL       -> rec+0xCD
		///   0x949DE4  vtbl+0xC  u8         -> rec+0xC8 (dword: status/farm)
		///   0x949DF5  vtbl+0xC  u16        -> rec+0xA8 (group)
		///   0x949E02  0x919560  STR        -> rec+0x24 (memo)
		///   0x949E24  0x919970  USERINFO   -> rec+0x40 .. rec+0xA3
		///   0x949E37  vtbl+0xC  u64        -> rec+0xB0
		///   0x949E45  vtbl+0xC  u8         -> rec+0xBC
		///
		/// rec+0xCC is the BLOCK flag, not a "settled" marker. Two other
		/// handlers prove it:
		///   0x94A422  mov byte ptr [esi+0xCC], 1   ; block
		///   0x94A582  mov byte ptr [esi+0xCC], 0   ; unblock
		/// and sub 6 only fires 0x91A5C0 ("send onlineme to %s") when the flag
		/// is 0, i.e. it asks for the status of friends but never of blocked
		/// users. Sending 1 put every roster row in the 遮断 tab, and because
		/// sub 19 (unblock) replayed the roster afterwards, every "遮断解除"
		/// click re-added another blocked row.
		///
		/// 0x919970 is the shared "read a character info block" routine (15
		/// call sites: room join, farm, user info, ...). It reads
		///   u32 | u32 | u32 | u32 | STR | STR | u64 | u64 | u8 | u8 | u32 | u32
		/// into rec+0x40/+0x4C/+0x48/+0x44/+0x50/+0x6C/+0x88/+0x90/+0x98/
		/// +0x99/+0x9C/+0xA0. The previous build stopped right after the memo,
		/// so every sub 6 row ran out of bytes inside that block and the parse
		/// never reached the push_back at 0x949EB9.
		/// </summary>
		private static byte[] FriendEntry(string nick, int status, int group)
		{
			return FriendEntry(nick, status, group, false);
		}

		/// <summary>
		/// FROZEN v110 — rec+0xCC 是遮断标记。客户端据此把人画进「遮断」页签，
		/// 且只有 rec+0xCC==0 时才会去问对方在线状态。所以：
		///   - 好友行 blocked=false，status 用真实在线状态（绿/灰分离）
		///   - 遮断行 blocked=true + status=0（永远灰，符合参考图「遮断全灰」）
		/// </summary>
		private static byte[] FriendEntry(string nick, int status, int group, bool blocked)
		{
			TlWriter w = TlWriter.Bare(160);
			w.Ansi(nick);                              // rec+0x00
			w.U8(blocked ? 1 : 0);                     // rec+0xCC blocked
			w.U8(0);                                   // rec+0xCD
			w.U8(blocked ? 0 : (status & 0xFF));       // rec+0xC8 status (0 = offline)
			w.U16((ushort)(group & 0xFFFF));           // rec+0xA8 group
			w.Ansi("");                                // rec+0x24 memo
			w.U32(0);                                  // rec+0x40 userinfo.0
			w.U32(0);                                  // rec+0x4C userinfo.1
			w.U32(0);                                  // rec+0x48 userinfo.2
			w.U32(0);                                  // rec+0x44 userinfo.3
			w.Ansi(nick);                              // rec+0x50 display name
			w.Ansi("");                                // rec+0x6C
			w.U64(0);                                  // rec+0x88
			w.U64(0);                                  // rec+0x90
			w.U8(0);                                   // rec+0x98
			w.U8(0);                                   // rec+0x99
			w.U32(0);                                  // rec+0x9C
			w.U32(0);                                  // rec+0xA0
			w.U64(0);                                  // rec+0xB0
			w.U8(0);                                   // rec+0xBC
			return w.Payload();
		}

		/// <summary>
		/// Replay the roster as one sub 6 per friend, then sub 7.
		///
		/// sub 7 (0x949F00) carries no payload: it re-sorts the roster and calls
		/// 0x9193B0, which is what actually dials the community port:
		///   0x9193B8  mov byte ptr [esi+0xA0A5], 1
		///   0x9193CD  test al,al                    ; [esi+0xA064] connected?
		///   0x9193CF  jne done
		///   0x9193D8  call dword ptr [0xaf020c]     ; connect
		/// Without it the client never opens 9502 and every friend action says
		/// "コミュニティー サーバーに接続できませんでした。"
		/// </summary>
		private static void SendFriendLists(NetworkStream stream, TlLink link, TlDb db, Session session, bool wide)
		{
			int me = session.AccountId ?? 0;
			// Order matters: the 友達 tab is a group tree, so the group node has
			// to exist before the roster rows that hang off it are delivered.
			// Previously the rows went out first and the only thing that ever
			// created a node was the separate sub 31 request.
			SendFriendGroup(stream, link, wide);

			// ===== v143 BUGFIX：重复行 / 数量叠加 =====
			//
			// V137 一直用 sub12 做"先清后建"，但实测分发表证明：
			//   0x94B14C[12] = 0x1F  ->  sub 12 命中 idx31 = 0x94B0A1（纯返回）
			//   0x94B14C[11] = 0x08  ->  sub 11 命中 idx8  = 0x94A292（真正的删除）
			//
			// 0x94A292 的删除逻辑（逐条实证）：
			//   0x94A294 push 1 ; vtbl+0xC -> u8            ; 一个字节参数
			//   0x94A2B7 [esp+0xA2D0] = 0x10
			//   0x94A2C2 0x919560 -> STR                    ; 名字
			//   0x94A2C7 esi = [+0xA330] ; cmp esi,[+0xA334]
			//   0x94A2E0 loop: [0xaf02C4](row,&name) 按名匹配，步长 0xD0
			//   0x94A304 命中 -> push row
			//   0x94A310 call 0x91DC90(+0xA32C, row)        ; 从容器 erase 单条
			//   0x94A332 vtbl+0x9E8(u8, name)               ; 移除树节点
			//
			// 也就是说：**sub12 从来没被客户端处理过**，每次登录只是把
			// sub6 行无脑 push_back 一遍（0x949EB9，零去重），于是同名行
			// 越叠越多。正确做法是发 sub11 清，再发 sub6 建，各一次即可。
			//
			// 另一个叠加源：pending 里的名字如果同时也在好友表里，
			// 会被 sub6 建两遍。下面统一去重。
			List<string> friends = FriendsOf(me);
			List<string> blocked = BlockedOf(me);
			List<string> pending = PendingOf(me);

			// 去重：已成立好友优先；已在好友表里的不再作为 pending 下发。
			List<string> pendOnly = new List<string>();
			foreach (string nick in pending)
			{
				if (!string.IsNullOrEmpty(nick)
					&& !friends.Contains(nick)
					&& !pendOnly.Contains(nick))
				{
					pendOnly.Add(nick);
				}
			}

			// 1) 先用 sub11 逐个清掉三类名字（各一次，客户端会删所有同名行）
			foreach (string nick in friends)
			{
				Send(stream, link, Community(11,
					TlWriter.Bare(48).U8(0).Ansi(nick).Payload(), wide));
			}
			foreach (string nick in blocked)
			{
				Send(stream, link, Community(11,
					TlWriter.Bare(48).U8(0).Ansi(nick).Payload(), wide));
			}
			foreach (string nick in pendOnly)
			{
				Send(stream, link, Community(11,
					TlWriter.Bare(48).U8(0).Ansi(nick).Payload(), wide));
			}

			// 2) 再各建一条 sub6 记录行
			foreach (string nick in friends)
			{
				// 好友行 blocked=false + 真实在线状态；rec+0xA8 必须等于
				// 节点 key（0x719A89）。
				Send(stream, link, Community(6,
					FriendEntry(nick, StatusOfNick(nick), FriendRowGroup()), wide));
			}
			foreach (string nick in blocked)
			{
				Send(stream, link, Community(6, FriendEntry(nick, 0, FriendRowGroup(), true), wide));
			}
			foreach (string nick in pendOnly)
			{
				// status=4 = 待确认（0x95A412 每帧会把 3/4/5 归零，
				// 但 pending set(+0x40) 保留，sub8 受諾依旧有效）
				Send(stream, link, Community(6,
					FriendEntry(nick, 4, FriendRowGroup()), wide));
			}

			TlLog.Info("community friend roster replayed " + friends.Count + " rows, "
				+ blocked.Count + " blocked, " + pendOnly.Count + " pending (sub11 clear + sub6 build)");
			Send(stream, link, Community(7, null, wide));
		}

		/// <summary>
		/// GET_FRIEND_GROUP_ACK (sub 32, handler 0x949FDF).
		///
		///   0x94A017 0x919560 -> str_a   (first string on the wire)
		///   0x94A026 0x919560 -> str_b   (second string on the wire)
		///   0x94A03A push &str_b
		///   0x94A042 push &str_a         ; last push = arg1
		///   0x94A043 call [eax+0xA4C]    ; __thiscall -> arg1 = str_a, arg2 = str_b
		///
		/// So the wire order is (name, parent). The client echoes str_a back as
		/// the group name in its sub 10 member query, which confirms str_a is
		/// the node key.
		/// FROZEN v115 -- 两个串已固化（FriendGroupName / FriendGroupParent）。
		///   gname1 曾设为空字符串时客户端会建「无名节点」，页签什么都画
		///   不出来 —— 组名必须是非空文字。
		/// </summary>
		private static void SendFriendGroup(NetworkStream stream, TlLink link, bool wide)
		{
			TlWriter g = TlWriter.Bare(64);
			g.Ansi(FriendGroupName).Ansi(FriendGroupParent);
			Send(stream, link, Community(32, g.Payload(), wide));
			TlLog.Info("community friend group -> ('" + FriendGroupName + "', '" + FriendGroupParent + "')");
		}

		/// <summary>
		/// Community sub-opcode is always a single byte on the wire; values
		/// above 0xFE escape as FF + u16. The client's dispatcher at 0x9495E0
		/// reads exactly one byte and only falls back to a u16 on 0xFF, so the
		/// old "wide" echo (which mirrored how the request happened to be
		/// framed) could emit a two-byte sub and shift the whole body.
		/// </summary>
		private static byte[] Community(int sub, byte[] fields, bool wide)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.COMMUNITY_ENVELOPE);
			TlWriter op = TlWriter.Bare(4);
			TlOpcode.Write(op, sub);
			w.Bytes(op.Payload());
			if (fields != null && fields.Length > 0)
			{
				w.Bytes(fields);
			}
			return w.Payload();
		}

		/// <summary>
		/// Push a payload to every live socket owned by a user number. Used to
		/// hand a friend request / roster entry to the other party while it is
		/// still logged in, instead of leaving it in a queue that only drains
		/// on their next login.
		/// </summary>
		private static void PushToUser(int userNum, byte[] payload)
		{
			if (userNum <= 0 || payload == null)
			{
				return;
			}
			List<Live> targets = new List<Live>();
			lock (SendLock)
			{
				foreach (Live live in Lives)
				{
					if (live.UserNum == userNum && live.Stream != null && live.Link != null)
					{
						targets.Add(live);
					}
				}
			}
			foreach (Live target in targets)
			{
				try
				{
					Send(target.Stream, target.Link, payload);
				}
				catch (Exception ex)
				{
					TlLog.Warn("community push to " + userNum + " failed " + ex.Message);
				}
			}
		}

		/// <summary>
		/// v147 -- 统一的「座位准备状态」写入 + 广播。
		///
		/// 原来这段逻辑内联在 sub543 分支里，接力赛走的是 sub538，于是永远
		/// 没被调用，Seat.Ready 恒为 false，RelayStartGate 规则 5 必然拒绝。
		///
		/// 行为：
		///   1) 写 Seat.Ready（按 session.GameIndex 定位座位）
		///   2) 回 READY_STATUS(544) = U8 index + U8 ready，广播给全房
		///   3) 房主按准备时，在接力赛中把它当作「已准备」之外，
		///      还顺手把 TeamPicked 缺失的座位补齐（见 RelayStartGate 注释）
		/// </summary>
		private static void MarkSeatReady(NetworkStream stream, TlLink link,
			Session session, bool ready, int sub)
		{
			int index = session.GameIndex ?? 0;
			int readyRoomId = session.RoomId;
			lock (RoomsLock)
			{
				GameRoom readyRoom;
				if (readyRoomId > 0 && Rooms.TryGetValue(readyRoomId, out readyRoom))
				{
					foreach (Seat seat in readyRoom.Seats)
					{
						if (seat.Index == index)
						{
							seat.Ready = ready;
							// v148：只有"明确取消准备"才算拦阻依据；
							// 恢复准备时把标记清掉。
							seat.ReadyDenied = !ready;
							break;
						}
					}
				}
			}
			byte[] status = new TlWriter((int)TlAgentPacket.READY_STATUS)
				.U8(index).Bool(ready).Payload();
			List<int> users = RoomUsers(readyRoomId);
			if (users.Count == 0)
			{
				Send(stream, link, status);
			}
			else
			{
				SendRoomNotes(NotesFor(users, status));
			}
			TlLog.Info("room ready index " + index + " " + (ready ? 1 : 0)
				+ " via sub " + sub);
		}

		/// <summary>
		/// v151 -- 接力赛交棒：把「当前跑者」从 index 交给他同队的下一棒。
		///
		/// 现象（用户实测 + 截图）：
		///   LAP 1/3 → 2/3 → 3/3 全程都是同一个玩家在跑，
		///   冲线时 559/561 正常发出、服务端也回了 560/562，
		///   但棒子交不出去，接棒小游戏（BAD / GOOD / COOL）也从不触发。
		///
		/// 原因：服务端只做了「回执」，从来没做过「换人」。
		///   客户端在接力赛里靠 ROOM_SLOT_CHANGE_STATE(570) 才知道
		///   "该轮到谁跑了"。服务端从未发过 570（全日志 0 条），
		///   所以每个人的客户端都认为"我还是跑者"，于是自己连跑三圈。
		///
		/// 570 的 body 按本工程既有房间包的惯例（U8 index + U8 value）：
		///     U8 targetIndex : 接棒人座位号
		///     U8 leg         : 他跑第几棒（1..3）
		/// 全房广播，所有客户端据此切换"当前跑者"高亮与操作权。
		/// </summary>
		private static void HandOffRelayBaton(int roomId, int fromIndex)
		{
			if (roomId <= 0)
			{
				return;
			}
			int targetIndex = -1;
			int targetLeg = 0;
			int team = 0;
			lock (RoomsLock)
			{
				GameRoom room;
				if (!Rooms.TryGetValue(roomId, out room))
				{
					return;
				}
				Seat cur = null;
				foreach (Seat s in room.Seats)
				{
					if (s.Index == fromIndex)
					{
						cur = s;
						break;
					}
				}
				if (cur == null)
				{
					TlLog.Warn("relay handoff: no seat for index " + fromIndex);
					return;
				}
				team = cur.Team;
				// 同队里找 leg 最小的、且还没跑过的下一位。
				// 客户端棒次 1..3，跑完 3 就是这一队结束。
				int curLeg = cur.RelayLeg > 0 ? cur.RelayLeg : 0;
				int bestLeg = int.MaxValue;
				foreach (Seat s in room.Seats)
				{
					if (s.Index == fromIndex)
					{
						continue;
					}
					if (s.Team != team || team <= 0)
					{
						continue;
					}
					if (s.RelayLeg <= curLeg)
					{
						continue;
					}
					if (s.RelayLeg < bestLeg)
					{
						bestLeg = s.RelayLeg;
						targetIndex = s.Index;
						targetLeg = s.RelayLeg;
					}
				}
			}
			if (targetIndex < 0)
			{
				TlLog.Info("relay handoff room " + roomId + " index " + fromIndex
					+ " team " + team + " -> no next leg (team finished)");
				return;
			}
			byte[] note = new TlWriter((int)TlAgentPacket.ROOM_SLOT_CHANGE_STATE)
				.U8(targetIndex).U8(targetLeg).Payload();
			List<int> users = RoomUsers(roomId);
			if (users.Count == 0)
			{
				return;
			}
			SendRoomNotes(NotesFor(users, note));
			TlLog.Info("relay handoff room " + roomId + " index " + fromIndex
				+ " -> index " + targetIndex + " leg " + targetLeg + " team " + team
				+ " (op570 to " + users.Count + ")");
		}

		private static void HandleRoom(NetworkStream stream, TlLink link, TlDb db, Session session, string remote, TlReader reader)
		{
			if (reader.Remaining < 1)
			{
				return;
			}
			int b0 = reader.U8();
			int sub = b0 == 0xFF ? reader.U16() : b0;
			if (sub == (int)TlAgentPacket.FARM_OBJECT_LOCK_INFO_REQ)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.FARM_OBJECT_LOCK_INFO_ACK).U32(0).Payload());
				return;
			}
			if (sub == (int)TlAgentPacket.CHAT)
			{
				if (reader.Remaining < 2)
				{
					return;
				}
				int len = reader.U16();
				if (len <= 0 || reader.Remaining < len)
				{
					return;
				}
				byte[] buf = reader.Bytes(len);
				int index = session.GameIndex ?? 0;
				byte[] chat = new TlWriter((int)TlAgentPacket.CHAT).U8(index).U16(buf.Length).Bytes(buf).Payload();
				List<int> users = RoomUsers(session.RoomId);
				if (users.Count == 0)
				{
					Send(stream, link, chat);
				}
				else
				{
					SendRoomNotes(NotesFor(users, chat));
				}
				TlLog.Info("room chat index " + index + " bytes " + buf.Length + " -> " + (users.Count == 0 ? 1 : users.Count));
				return;
			}
			// ==========================================================
			// ★ v147 -- 「Ready状態の人がいません」的真正根因（实测取证）
			//
			// 日志 20261213_060730_tl.log 里接力赛房间整场只有：
			//     room sub 538 bytes=1   × 6
			//     room sub 543           × 0   ← 一条都没有
			// 而 sub543 是服务端唯一会写 Seat.Ready 的入口。
			//
			// 也就是说：客户端在**接力赛房间**按「准备」发的是 sub 538，
			// 不是 543。服务端把 538 落到末尾 "room sub 538 bytes=1" 的
			// 兜底分支丢掉，Seat.Ready 永远是 false，于是 RelayStartGate
			// 规则 5 判出 "relay member not ready index 0"，客户端弹
			// 「Ready状態の人がいません。」—— 与用户现象完全一致。
			//
			// 历史上 room ready 只在给人赛（kind 1）出现过，而接力赛
			// 从来没有任何一条 room start counting，说明接力赛准备这条
			// 路径一直没接上过（V132 只重构了门禁判定，没接准入口）。
			//
			// 修法：538 与 543 都当准备信号处理，body 同为 1 字节。
			//   body=1 -> 已准备；body=0 -> 取消准备。
			// 两者共用同一段实现，避免以后又分叉。
			// ==========================================================
			if (sub == 543 || sub == (int)TlAgentPacket.UNK_538)
			{
				// body 缺失时按「按下准备」处理：接力赛房间点准备按钮
				// 就是一次 ready 请求，不该因为没带字节就丢弃。
				bool ready = reader.Remaining >= 1 ? (reader.U8() != 0) : true;
				MarkSeatReady(stream, link, session, ready, sub);
				return;
			}
			if (sub == (int)TlAgentPacket.UNK_518 || sub == (int)TlAgentPacket.COUNTER_REPORT)
			{
				TlLog.Info("room sub " + sub + " report");
				return;
			}
			if (sub == (int)TlAgentPacket.CHANGE_MAP_REQ)
			{
				if (reader.Remaining != 2)
				{
					TlLog.Info("room map rejected bytes=" + reader.Remaining);
					return;
				}
				int map = reader.U16();
				byte[] changed = new TlWriter((int)TlAgentPacket.MAP_CHANGED).U16(map).Payload();
				Send(stream, link, changed);
				int userNum = session.AccountId ?? 0;
				List<int> others = new List<int>();
				lock (RoomsLock)
				{
					GameRoom room;
					if (session.RoomId > 0 && Rooms.TryGetValue(session.RoomId, out room))
					{
						room.Map = map;
						foreach (Seat seat in room.Seats)
						{
							if (seat.UserNum != userNum)
							{
								others.Add(seat.UserNum);
							}
						}
					}
				}
				SendRoomNotes(NotesFor(others, changed));
				TlLog.Info("room map " + map);
				return;
			}
			if (sub == 575)
			{
				if (reader.Remaining < 3)
				{
					TlLog.Info("room start truncated bytes=" + reader.Remaining);
					return;
				}
				int map = reader.U16();
				int mode = reader.U8();
				int index = session.GameIndex ?? 0;
				int master = -1;
				lock (RoomsLock)
				{
					GameRoom room;
					if (session.RoomId > 0 && Rooms.TryGetValue(session.RoomId, out room))
					{
						master = room.Master;
					}
				}
				if (master < 0 || index != master)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.REUQEST_CANT_START_COUNTING_ACK).Payload());
					TlLog.Info("room start denied index " + index + " master " + master);
					return;
				}
				// ==========================================================
				// ★ v127 -- 三种比赛的门禁彻底分开（团体战 / 个人赛 / 接力赛）
				//
				// 反汇编依据（当前客户端 trgame.exe，md5 0ed742de）：
				//   点开始函数 0x735510 本地判定，只做两条检查：
				//     0x7355D2  mov cl,[esi+0x1b9]   房间 setting 开关
				//     0x7355E6  mov ecx,[edi+0x1108] 座位计数（seat+0x5c != 0 的座位数）
				//     0x7355ED  cmp ecx,[eax+0x1e8]-1
				//     0x7355F1  push 0xb1f93c = CANNOT_START_GAME_INSUFFICIENT_PLAYER
				//     0x735669  mov eax,[edi+0x1108] / test eax,eax
				//     0x735673  push 0xb3a39c = FAILED_START_GAME_READY_PLAYER
				//   计数来源 0x735730..0x73578F：遍历 [esi+0x464] 座位数组
				//     （[esi+0x468] 个数、0x190 步长），跳过空位、跳过 [edi+0x5d]，
				//     按 [edi+0x5c] 累加到 +0x1108 / +0x110c。
				//   → 该函数【完全不看队伍、不看 Ready】，所以三种比赛想弹不同
				//     文案只能靠服务端拒绝 + 下发错误码。
				//
				// 错误码通道是关键：op583 handler 0x960D11 读 1 字节：
				//   0x960D1A call 0x919330（读 1 字节）
				//   0x960D1F movzx eax,byte [ebp-0x332D0]
				//   0x960D2F call [edx+0x8d8] → 虚表项 0xb1dfb8 → 0x5A6970
				// 0x5A6970 是错误码分发（jmp [eax*4+0x5a6a60]）：
				//   code0 -> 0xb1c770 FAILED_START_GAME_INSUFFICIENT_PLAYER
				//   code1 -> 0xb1c74c FAILED_START_GAME_UNPREPARED_PLAYER
				//   code2 -> 0xb1c72c FAILED_START_GAME_INVALID_STATE
				//   code3 -> 0xb1c71c MISMATCHED_TEAM
				// 2013 版结构逐字节一致（0x94D824 / 0x94D8A6），证明是原生设计。
				//
				// 因此：op577(0x960C73) 只置 [esi+0xab00]=1、不弹窗 → 不能用来提示；
				//       op583 + code 才是唯一能让客户端弹指定文案的服务端手段。
				// ==========================================================
				int gateCode = -1;
				string gateWhy = null;
				int gateRoomKind = -1;
				if (session.RoomId > 0)
				{
					GameRoom gateRoom;
					List<Seat> gateSeats = null;
					lock (RoomsLock)
					{
						if (Rooms.TryGetValue(session.RoomId, out gateRoom))
						{
							gateSeats = new List<Seat>(gateRoom.Seats);
							gateRoomKind = gateRoom.Kind;
						}
					}
					if (gateSeats != null)
					{
						gateCode = CheckStartGate(gateRoom, gateSeats, index, out gateWhy);
					}
				}
				if (gateCode >= 0)
				{
					// op583：{U8 code}。客户端按 code 选文案并弹窗。
					Send(stream, link, new TlWriter(StartGateErrorOpcode).U8(gateCode).Payload());
					TlLog.Info("room start denied " + gateWhy + " kind " + (gateRoomKind)
						+ " code " + gateCode + " index " + index);
					return;
				}
				// --- end v127 ---
				byte[] ack = new TlWriter((int)TlAgentPacket.REQUEST_START_COUNTING_ACK).Payload();
				List<int> users = RoomUsers(session.RoomId);
				if (users.Count == 0)
				{
					Send(stream, link, ack);
				}
				else
				{
					SendRoomNotes(NotesFor(users, ack));
				}
				TlLog.Info("room start counting map " + map + " mode " + mode + " -> " + (users.Count == 0 ? 1 : users.Count));
				return;
			}
			if (sub == 548)
			{
				return;
			}
			if (sub == 581)
			{
				if (reader.Remaining < 7)
				{
					TlLog.Info("room go truncated bytes=" + reader.Remaining);
					return;
				}
				int map = reader.U16();
				int mode = reader.U8();
				uint seed = reader.U32();
				int index = session.GameIndex ?? 0;
				int master = -1;
				lock (RoomsLock)
				{
					GameRoom room;
					if (session.RoomId > 0 && Rooms.TryGetValue(session.RoomId, out room))
					{
						master = room.Master;
						if (index == room.Master)
						{
							room.Loading = true;
							room.Loaded.Clear();
							room.Goals.Clear();
							room.ResultSent = false;
							// Both of these are per-round. Leaving them armed across a
							// restart is what made the second round hang: the first
							// finisher saw a stale GoalWindow, so the countdown never
							// started and no result was ever published.
							room.ReturnArmed = false;
							if (room.GoalWindow != null)
							{
								room.GoalWindow.Dispose();
								room.GoalWindow = null;
							}
							if (room.ReturnTimer != null)
							{
								room.ReturnTimer.Dispose();
								room.ReturnTimer = null;
							}
							if (map != 0)
							{
								room.Map = map;
							}
						}
					}
				}
				if (master < 0 || index != master)
				{
					TlLog.Info("room go denied index " + index + " master " + master);
					return;
				}
				// A team battle where every seat sits on one team has no second
				// group to compare against; split them now, before the loading
				// screen freezes the seat colours.
				SendRoomNotes(BalanceTeams(session.RoomId));
				byte[] loading = new TlWriter((int)TlAgentPacket.START_LOADING_ACK).U16(map).U32(seed).Payload();
				List<int> users = RoomUsers(session.RoomId);
				if (users.Count == 0)
				{
					Send(stream, link, loading);
				}
				else
				{
					SendRoomNotes(NotesFor(users, loading));
				}
				TlLog.Info("room loading map " + map + " mode " + mode + " seed " + seed + " -> " + (users.Count == 0 ? 1 : users.Count));
				return;
			}
			if (sub == 587)
			{
				int userNum = session.AccountId ?? 0;
				int index = session.GameIndex ?? 0;
				int roomId = session.RoomId;
				bool waiting = false;
				lock (RoomsLock)
				{
					GameRoom room;
					if (roomId > 0 && Rooms.TryGetValue(roomId, out room) && room.Loading)
					{
						room.Loaded.Add(userNum);
						waiting = true;
					}
				}
				if (!waiting)
				{
					return;
				}
				byte[] ended = new TlWriter((int)TlAgentPacket.END_LOADING).U8(index).Payload();
				List<int> users = RoomUsers(roomId);
				if (users.Count > 0)
				{
					SendRoomNotes(NotesFor(users, ended));
				}
				SendRoomNotes(FinishLoadNotes(roomId));
				TlLog.Info("room load end index " + index);
				return;
			}
			if (sub == 628)
			{
				if (reader.Remaining < 16)
				{
					TlLog.Info("room goal truncated bytes=" + reader.Remaining);
					return;
				}
				uint ms = reader.U32();
				reader.U32();
				reader.U32();
				uint goal = reader.U32();
				int index = session.GameIndex ?? 0;
				int userNum = session.AccountId ?? 0;
				int roomId = session.RoomId;
				byte[] note = new TlWriter(629).U8(index).U32(ms).U32(goal).Payload();
				List<int> users = RoomUsers(roomId);
				if (users.Count == 0)
				{
					Send(stream, link, note);
				}
				else
				{
					SendRoomNotes(NotesFor(users, note));
				}
				lock (RoomsLock)
				{
					GameRoom room;
					if (roomId > 0 && Rooms.TryGetValue(roomId, out room))
					{
						bool have = false;
						foreach (GoalMark one in room.Goals)
						{
							if (one.UserNum == userNum)
							{
								have = true;
								break;
							}
						}
						if (!have)
						{
							if (ms == 0)
							{
								ms = 3600000;
							}
							room.Goals.Add(new GoalMark { UserNum = userNum, Index = index, Milliseconds = ms });
						}
					}
				}
				TlLog.Info("room goal index " + index + " ms " + ms + " type " + goal);
				NoteGoalWindow(roomId);
				return;
			}
			if (sub == (int)TlAgentPacket.FARM_CHANGE_FARM_NAME_REQ)
			{
				TlLog.Info("FARMREQ(513) 720 rem=" + reader.Remaining + " hex=" + reader.PeekHex(64));
				// 720 -> 721. The client sends the farm commands through the ROOM
				// envelope (513) once it is inside a farm room, NOT through the farm
				// envelope (333), so they have to be handled here.
				// Request : U32 farmUnique + String name
				// Reply   : bare opcode 721, U32 result + U32 farmUnique + String name
				// Client parse site 0x95D7B6 adopts the new name only when result == 0
				// AND farmUnique equals its own farm number, so both words must be
				// echoed back verbatim.
				int farmUnique = ResolveFarmId(reader.Remaining >= 4 ? (int)reader.U32() : 0, session);
				string newName = reader.Remaining >= 4 ? reader.String() : "";
				if (newName.Length == 0 || newName.Length > 20)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.FARM_CHANGE_FARM_NAME).U32(1).U32(farmUnique).String("").Payload());
					TlLog.Info("farm rename rejected len=" + newName.Length);
					return;
				}
				// FROZEN v44 -- 721 必须回 result + farmUnique + name 三段，
				// 客户端 0x95D7B6 两个条件都满足才采用新名字。
				SetFarmNameOf(farmUnique, newName);
				Send(stream, link, new TlWriter((int)TlAgentPacket.FARM_CHANGE_FARM_NAME).U32(0).U32(farmUnique).String(newName).Payload());
				// Keep the client's myFarm block (334 sub 18) in step with the new
				// name. The 721 reply only updates the dialog the player is typing
				// in; the farm HUD and the lobby farm piece read myFarm.
				Send(stream, link, FarmInfo(farmUnique, newName));
				TlLog.Info("farm rename farm=" + farmUnique + " -> '" + newName + "'");
				return;
			}
			if (sub == (int)TlAgentPacket.FARM_CHANGE_PUBLIC_MODE_REQ)
			{
				TlLog.Info("FARMREQ(513) 722 rem=" + reader.Remaining + " hex=" + reader.PeekHex(64));
				// 722 -> 723.
				// Request : U32 farmUnique + String password (empty string = public)
				// Reply   : bare opcode 723, U32 result; only when result == 0 does the
				//           client keep reading U32 farmUnique + U8 publicMode (0x95D8D3).
				// A non-zero result jumps to onRecvFarmChangePublicModeFailed and the
				// client just shows an error string.
				int farmUnique = ResolveFarmId(reader.Remaining >= 4 ? (int)reader.U32() : 0, session);
				string password = reader.Remaining >= 4 ? reader.String() : "";
				bool isPublic = password.Length == 0;
				// FROZEN v44 -- 这里只记 public 标志，password 本体【没有落盘】。
				// 见文件顶部 FROZEN v44 的「已知缺口」，不要误以为密码已实现。
				SetFarmPublicOf(farmUnique, isPublic);
				Send(stream, link, new TlWriter((int)TlAgentPacket.FARM_CHANGE_PUBLIC_MODE_FAILED).U32(0).U32(farmUnique).Bool(isPublic).Payload());
				// Refresh myFarm so the padlock state survives leaving the farm.
				// Resolve a non-empty fallback first: the client copies whatever
				// name comes back into its cached farm name, so passing "" here
				// would blank the HUD exactly like the old 725 echo did.
				TlCharacter self = Current(db, session);
				Send(stream, link, FarmInfo(farmUnique, FarmNameOf(farmUnique, self != null ? self.Nickname : "")));
				TlLog.Info("farm public mode farm=" + farmUnique + " public=" + (isPublic ? 1 : 0) + " pwlen=" + password.Length);
				return;
			}
			if (sub == 724)
			{
				TlLog.Info("FARMREQ(513) 724 rem=" + reader.Remaining + " hex=" + reader.PeekHex(64));
				// 724 -> 725. "Create / toggle talking farm".
				// Request (client writer 0x935D00, see the copy of this comment in
				// HandleFarm): U32 farmUnique, U8 talking, U8 type, U8 maxUsers,
				// U8 tail, String title. Byte 5 is the on/off switch -- byte 6 is
				// hard-wired to 1 by the client and reading it as "talking" made
				// the chat farm impossible to close.
				// Reply   : bare opcode 725, U32 result + U8 talking + U8 type +
				//           U8 public + U8 talking + String name (0x9314C0 layout).
				// Client wrapper 0x59EF40: result == 0 runs the success UI, result == 0xC0
				// shows FAILED_FARM_CHANGE_FARM_TALKING, any other value is ignored.
				// FROZEN v42 -- 字段顺序不能动：U32 farmId / U8 talking / U8 type /
				// U8 max / U8 tail / String。第 5 字节是 talking，第 6 字节恒 1。
				int farmUnique = ResolveFarmId(reader.Remaining >= 4 ? (int)reader.U32() : 0, session);
				int talkingFlag = reader.Remaining >= 1 ? reader.U8() : 1;
				int typeByte = reader.Remaining >= 1 ? reader.U8() : 1;
				int maxByte = reader.Remaining >= 1 ? reader.U8() : 0;
				int tailByte = reader.Remaining >= 1 ? reader.U8() : 0;
				string title = reader.Remaining >= 4 ? reader.String() : "";
				int talkMax = FarmMaxOf(farmUnique);
				if (maxByte >= 2 && maxByte <= FarmMaxPlayers)
				{
					talkMax = maxByte;
				}
				if (title.Length > 0)
				{
					SetFarmNameOf(farmUnique, title);
				}
				else
				{
					// The client caches whatever name comes back in 725 and overwrites
					// its own farm name with it, so echoing an empty string wipes the
					// name in the HUD ("建立聊天农场后农场名称直接被净空").
					TlCharacter talker = Current(db, session);
					title = FarmNameOf(farmUnique, talker != null ? talker.Nickname : "");
				}
				SetFarmTalkingOf(farmUnique, talkingFlag != 0);
				SetFarmMaxOf(farmUnique, talkMax);
				Send(stream, link, new TlWriter((int)TlAgentPacket.FARM_CHANGE_TALKING_MODE)
					.Bytes(FarmTalkingModeBody(farmUnique, talkMax, talkingFlag != 0, title)).Payload());
				// Push the authoritative farm struct right after 725. The 725
				// wrapper only patches the cached name; capacity, public flag and
				// rental period all live in myFarm, and the in-farm HUD header
				// ("名前 / 人数") reads it from there.
				Send(stream, link, FarmInfo(farmUnique, title));
				// v144 -- 同 333 那条：房间内所有人同步顶栏与列表状态。
				List<int> roomMates2 = RoomUsers(900000 + GameKindFarm + farmUnique);
				if (roomMates2.Count > 0)
				{
					SendRoomNotes(NotesFor(roomMates2, new TlWriter((int)TlAgentPacket.FARM_CHANGE_TALKING_MODE)
						.Bytes(FarmTalkingModeBody(farmUnique, talkMax, talkingFlag != 0, title)).Payload()));
					SendRoomNotes(NotesFor(roomMates2, FarmInfo(farmUnique, title, true)));
				}
				TlLog.Info("farm talking farm=" + farmUnique + " talking=" + talkingFlag
					+ " type=" + typeByte + " maxByte=" + maxByte + " tail=" + tailByte
					+ " -> max=" + talkMax + " public=" + (FarmPublicOf(farmUnique) ? 1 : 0)
					+ " title='" + title + "'");
				return;
			}
			if (sub == (int)TlAgentPacket.UNK_549)
			{
				// 549 = ROOM_PLAYER_SELECT_TEAM_REQ, body is a single byte (team id).
				// Reply 550 = U8(index) + U8(team), broadcast to the whole room so every
				// client's team panel updates. 551 = already-ready rejection, no body.
				if (reader.Remaining < 1)
				{
					TlLog.Info("room select team truncated");
					return;
				}
				int team = reader.U8();
				int index = session.GameIndex ?? 0;
				int roomId = session.RoomId;
				bool alreadyReady = false;
				lock (RoomsLock)
				{
					GameRoom room;
					if (roomId > 0 && Rooms.TryGetValue(roomId, out room))
					{
						foreach (Seat seat in room.Seats)
						{
							if (seat.Index == index)
							{
								alreadyReady = seat.Ready;
								if (!alreadyReady)
								{
									seat.Team = team;
								}
								break;
							}
						}
					}
				}
				if (alreadyReady)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.ROOM_PLAYER_SELECT_TEAM_FAILED_ALREADY_READY).Payload());
					TlLog.Info("room select team denied ready index " + index);
					return;
				}
				byte[] teamNote = new TlWriter((int)TlAgentPacket.ROOM_PLAYER_SELECT_TEAM).U8(index).U8(team).Payload();
				List<int> teamUsers = RoomUsers(roomId);
				if (teamUsers.Count == 0)
				{
					Send(stream, link, teamNote);
				}
				else
				{
					SendRoomNotes(NotesFor(teamUsers, teamNote));
				}
				TlLog.Info("room select team index " + index + " team " + team + " -> " + (teamUsers.Count == 0 ? 1 : teamUsers.Count));
				return;
			}
			// --------------------------------------------------------------
			// 接力赛（ relay / リレー ）房间队伍与棒次。
			//
			// 客户端在リレー房间里点 TeamA..F / 棒次 / 左右 Wait 时发 sub 552，
			// body = 1 字节的选择码（3..20，见下）；点「Team 自動選択」发 sub 555
			// （无 body）。这两个 opcode 以前完全没处理，客户端发出后收不到任何
			// 回应，于是按钮全部点了没反应 —— 这就是「A~F 选不了、Wait 按不了、
			// 棒次选不了、自動選択 没反应」的根因。
			//
			// 从客户端 0x922410 的调用点逆出来的选码规律（每个队伍 3 个棒次）：
			//   TeamA -> 3,4,5     TeamB -> 6,7,8     TeamC -> 9,10,11
			//   TeamD -> 12,13,14  TeamE -> 15,16,17  TeamF -> 18,19,20
			//   wait1_btn / wait2_btn 也走 552（参数编码在 0x73a2d6 / 0x73a311）。
			//
			// 回包 553 = ROOM_PLAYER_SELECT_RELAY_TEAM，格式与已工作的 550
			// （U8 index + U8 value）同构，广播给全房，让每个客户端更新队伍栏。
			// --------------------------------------------------------------
			if (sub == 552)
			{
				if (reader.Remaining < 1)
				{
					TlLog.Info("room relay select truncated");
					return;
				}
				int selection = reader.U8();
				int index = session.GameIndex ?? 0;
				int roomId = session.RoomId;
				lock (RoomsLock)
				{
					GameRoom room;
					if (roomId > 0 && Rooms.TryGetValue(roomId, out room))
					{
						foreach (Seat seat in room.Seats)
						{
							if (seat.Index == index)
							{
								// 选码 3..20 = 队伍 A..F 的 3 个棒次 -> 队伍 1..6。
								// 选码 1/2 = 左右 Wait，不是队伍选择，不能写进 Team
								// （否则等下按队伍统计人数时会把 Wait 当成选了 A/B 队）。
								if (selection >= 3 && selection <= 20)
								{
									seat.Team = ((selection - 3) / 3) + 1;
									// v151：同一次选码里拆出棒次 1..3。
									// 每队三个棒次连续排列：3,4,5 -> leg 1,2,3。
									seat.RelayLeg = ((selection - 3) % 3) + 1;
								}
								// ★ v127：接力赛门禁要区分「没入队伍」和「选了等待位」，
								//   所以只要收到 1..20 任一合法选码就记 TeamPicked。
								//   选 1/2（Wait）时 Team 保持 0，但已"入座选过"。
								if (selection >= 1 && selection <= 20)
								{
									seat.TeamPicked = true;
								}
								break;
							}
						}
					}
				}
				byte[] note = new TlWriter((int)TlAgentPacket.ROOM_PLAYER_SELECT_RELAY_TEAM)
					.U8(index).U8(selection).Payload();
				List<int> users = RoomUsers(roomId);
				if (users.Count == 0)
				{
					Send(stream, link, note);
				}
				else
				{
					SendRoomNotes(NotesFor(users, note));
				}
				TlLog.Info("room relay select index " + index + " sel " + selection
					+ " -> " + (users.Count == 0 ? 1 : users.Count));
				return;
			}
			if (sub == 555)
			{
				// 「Team 自動選択」：按座位顺序轮流分配 6 个队伍，逐条回 553。
				//
				// ★ v147 -- 原来这里只写 seat.Team，**不写 seat.TeamPicked**。
				// 而 RelayStartGate 规则 3 判的是 TeamPicked：
				//     if (seat.TeamPicked && seat.Team >= 1 && seat.Team <= 6) ...
				//     else unpicked++;
				// 于是「自动選択」之后所有座位都被算成「还没选队」，
				// 门禁报 relay unpicked=N —— 日志实证：
				//     15:48:22 room relay auto-team 6 seat(s) -> 6
				//     15:48:48 room start denied relay unpicked=1
				//                        teams[1:0 2:0 3:0 4:0 5:3 6:2] players=6
				// 这里补上 TeamPicked，与 sub552 手动选队保持一致。
				int roomId = session.RoomId;
				List<KeyValuePair<int, int>> picks = new List<KeyValuePair<int, int>>();
				lock (RoomsLock)
				{
					GameRoom room;
					if (roomId > 0 && Rooms.TryGetValue(roomId, out room))
					{
						for (int i = 0; i < room.Seats.Count; i++)
						{
							Seat seat = room.Seats[i];
							int team = (i % 6) + 1;
							seat.Team = team;
							seat.TeamPicked = true;
							// 每队第 1 棒：选码 = (team-1)*3 + 3。
							int selection = (team - 1) * 3 + 3;
							// v151：自动选择默认给第 1 棒，后续由玩家自己改。
							seat.RelayLeg = 1;
							picks.Add(new KeyValuePair<int, int>(seat.Index, selection));
						}
					}
				}
				List<byte[]> notes = new List<byte[]>();
				foreach (KeyValuePair<int, int> pick in picks)
				{
					notes.Add(new TlWriter((int)TlAgentPacket.ROOM_PLAYER_SELECT_RELAY_TEAM)
						.U8(pick.Key).U8(pick.Value).Payload());
				}
				List<int> users = RoomUsers(roomId);
				foreach (byte[] note in notes)
				{
					if (users.Count == 0)
					{
						Send(stream, link, note);
					}
					else
					{
						SendRoomNotes(NotesFor(users, note));
					}
				}
				TlLog.Info("room relay auto-team " + notes.Count + " seat(s) -> "
					+ (users.Count == 0 ? 1 : users.Count));
				return;
			}
			// ==========================================================
			// ★ v150 -- 接力赛换棒：559/561 是请求，必须回 560/562。
			//
			// v149 的做法是把 559/561 原样回给全房（含发起者），结果为：
			//   17:23:20.477 SEND len=3 hex=FF-2F-02   -> 559（把请求当响应发回去）
			// 客户端收到自己发出的 559 重复包，状态机不认，冲线后依旧卡住。
			//
			// 枚举里这四个号是连续成对的：
			//   UNK_559 / UNK_560   ← 请求 / 应答
			//   UNK_561 / UNK_562   ← 请求 / 应答
			// 与 545/546(CHANGE_MAP_REQ/MAP_CHANGED)、
			//     549/550、557/558 这些已成对的房间包同一命名规律。
			//
			// 实测时序（第一棒冲线瞬间）：
			//   621（位置同步）-> 约 10 秒 -> 559 -> 0.5 秒 -> 561
			// 所以：
			//   559 = 「我这一棒跑完了，请求交棒」
			//   561 = 「交棒动作确认」
			// 服务端必须分别回 560 / 562，客户端才推进 LAP。
			//
			// 621 = 对手位置/状态同步（43 字节，密文，按接收者密钥加密），
			// **不能跨玩家转发**（别人解不开）。这里只记录不转发。
			// ==========================================================
			if (sub == 559 || sub == 561)
			{
				byte[] raw = reader.Remaining > 0 ? reader.Bytes(reader.Remaining) : new byte[0];
				int rid = session.RoomId;
				int idx = session.GameIndex ?? 0;
				// 559 -> 560，561 -> 562
				int reply = sub + 1;
				byte[] ack = new TlWriter(reply).Bytes(raw).Payload();
				List<int> relayUsers = RoomUsers(rid);
				if (relayUsers.Count == 0)
				{
					Send(stream, link, ack);
				}
				else
				{
					SendRoomNotes(NotesFor(relayUsers, ack));
				}
				TlLog.Info("room relay baton sub " + sub + " -> ack " + reply
					+ " index " + idx + " -> " + (relayUsers.Count == 0 ? 1 : relayUsers.Count));
				// ★ v151 -- 交棒：把跑者交给同队的下一棒。
				// 559 是「我这一棒跑完了」，此时必须让同队的 leg+1 接替跑者，
				// 否则客户端会一直让本人继续跑（实测 LAP 1/3→2/3→3/3 全是 index 0）。
				if (sub == 559)
				{
					HandOffRelayBaton(rid, idx);
				}
				return;
			}
			if (sub == 621)
			{
				// 位置/状态同步（密文，按接收者密钥加密），中继无意义，只记录。
				int n621 = reader.Remaining;
				if (n621 > 0)
				{
					reader.Bytes(n621);
				}
				TlLog.Info("room relay sync sub 621 index " + (session.GameIndex ?? 0)
					+ " bytes " + n621 + " (not relayed: per-recipient cipher)");
				return;
			}
			TlLog.Info("room sub " + sub + " bytes=" + reader.Remaining);
		}

		// ------------------------------------------------------------------
		// Quest completion state (TalesBook unlock).
		//
		// Why this exists at all: the 童話書 (TalesBook) button in the top-right
		// corner stays GREY until the client believes the player owns the book.
		// The book is handed out by quest 100 「テイルズブックの支給を受ける」
		// (essennewquest.fdQuestNum = 100, fdQuestType = 1, NPC 32 = the clown
		// in the town square), and the client decides "owned" from its
		// COMPLETED-QUEST LIST - which it only ever gets from packet 344
		// (GET_QUEST_INFO_EX_OK).  We used to answer that with a bare U32(0),
		// i.e. "you have completed zero quests", so the moment anything
		// refreshed the list the icon dropped back to grey.  That is exactly
		// the "点不亮" the user sees: the icon lights for one frame right after
		// the report (the client's local callback), then reverts.
		//
		// Wire format of 344, decoded from the client's own handler 0x95DDF5
		// (dispatch table 0x963E38, index 344):
		//     U32 count
		//     count * 24 raw bytes        <- 0x921480 = reader->ReadBytes(dst, 0x18)
		// The client then builds a lookup key from dwords 0, 1 and 3
		// (0x95DE45..0x95DE4E calls 0x8CCD30(a,b,c) which is just a 3-dword
		// tuple constructor), so those three are the identity fields and
		// dword 3 is the state.
		//
		// FROZEN v54 -- 曾经这里是 friendopt.ini 的 questinfo 开关
		// (off / all / <n>)，现在全部收掉，固定回「任务 100 已完成」。
		// 理由见 BookQuestNum 常量与 QuestInfoBody 上方注释。
		// ------------------------------------------------------------------
		// ==================================================================
		// FROZEN v53 -- 任务进度：DB 为准（表 tbluserquest），ini 只做一次性迁移。
		//
		// ★ v46..v52 的写法是把「已完成任务」存在 queststate.ini 里，那是唯一副本：
		//   误删、被整理配置时改坏、换机器忘了拷，记录就永久没了 ——
		//   后果是童话书退回未点亮 + 新手任务重复弹窗。
		//   玩家进度必须进 DB，跟着 talesland_db 一起备份/还原。
		//
		// ★ 迁移策略（安全第一）：
		//   只在【表里一行都没有】的时候，才把 queststate.ini 的内容导进去一次。
		//   导完就以 DB 为准，之后文件存在与否、内容是什么，都不再读取。
		//   所以：删掉 queststate.ini 不会造成任何数据损失。
		//
		// ★ 每次调用都直接查 DB（单行主键查询，本地 MySQL 开销可忽略），
		//   不做进程内缓存 —— 缓存才是「改了 DB 不生效」「重启才生效」的根源。
		// ==================================================================
		private static readonly object QuestStateLock = new object();
		private static bool _questStateLoaded;
		private static string _questStatePath;

		private static string QuestStatePath
		{
			get
			{
				if (_questStatePath == null)
				{
					_questStatePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "queststate.ini");
				}
				return _questStatePath;
			}
		}

		private static void EnsureQuestState()
		{
			if (_questStateLoaded)
			{
				return;
			}
			lock (QuestStateLock)
			{
				if (_questStateLoaded)
				{
					return;
				}
				_questStateLoaded = true;
				if (Database == null)
				{
					TlLog.Warn("quest state: db not ready, skip");
					return;
				}
				try
				{
					Database.EnsureQuestSchema();
				}
				catch (Exception ex)
				{
					TlLog.Warn("quest schema ensure failed: " + ex.Message);
					return;
				}
				try
				{
					long rows = Database.QuestRowCount();
					if (rows > 0)
					{
						TlLog.Info("quest state: db rows=" + rows + " (authoritative, ini ignored)");
						return;
					}
					string path = QuestStatePath;
					if (!File.Exists(path))
					{
						TlLog.Info("quest state: db empty, no queststate.ini to migrate");
						return;
					}
					int accounts = 0;
					int quests = 0;
					foreach (string raw in File.ReadAllLines(path))
					{
						string line = raw.Trim();
						if (line.Length == 0 || line[0] == '#' || line[0] == ';')
						{
							continue;
						}
						int eq = line.IndexOf('=');
						if (eq <= 0)
						{
							continue;
						}
						int userNum;
						if (!int.TryParse(line.Substring(0, eq).Trim(), out userNum) || userNum <= 0)
						{
							continue;
						}
						bool any = false;
						foreach (string part in line.Substring(eq + 1).Split(','))
						{
							int quest;
							if (int.TryParse(part.Trim(), out quest) && quest > 0)
							{
								if (Database.CompleteQuest(userNum, quest))
								{
									quests++;
								}
								any = true;
							}
						}
						if (any)
						{
							accounts++;
						}
					}
					TlLog.Info("queststate.ini migrated to tbluserquest: " + accounts + " account(s), " + quests + " quest(s)");
				}
				catch (Exception ex)
				{
					TlLog.Warn("queststate.ini migrate failed: " + ex.Message);
				}
			}
		}

		private static void CompleteQuestOf(int userNum, int questNum)
		{
			if (userNum <= 0 || questNum <= 0)
			{
				return;
			}
			EnsureQuestState();
			if (Database == null)
			{
				return;
			}
			try
			{
				if (Database.CompleteQuest(userNum, questNum))
				{
					TlLog.Info("quest progress saved user=" + userNum + " quest=" + questNum);
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("quest progress save failed: " + ex.Message);
			}
		}

		private static List<int> CompletedQuestsOf(int userNum)
		{
			EnsureQuestState();
			if (Database == null || userNum <= 0)
			{
				return new List<int>();
			}
			try
			{
				return Database.CompletedQuests(userNum);
			}
			catch (Exception ex)
			{
				TlLog.Warn("quest progress read failed: " + ex.Message);
				return new List<int>();
			}
		}

		// ==================================================================
		// FROZEN v48 -- 「任务完成 -> 童话书解锁」的真实通路。
		//
		// ★ 门禁在哪（trgame.exe 原版，未打任何补丁）：
		//   开书命令 0x8B6 的 handler 在 0x40754C 判门禁：
		//       0x40754C  call 0x94FCD0          ; eax = 全局单例 0xCB0DC0
		//       0x407551  test byte [eax+0xAA18], 0x20
		//       0x407558  jle  0x407600          ; 该位为 0 -> 直接返回，不开书
		//       0x40755E  call 0x84CF80          ; UserBook 单例
		//       0x407565  call 0x84D9B0          ; 正常开书
		//   所以门禁 = 单例 +0xAA18（绝对地址 0xCB3DE0）的 bit 0x20。
		//
		//   注：test 后面跟 jle 看着别扭，其实是 MSVC 的正常产物 ——
		//   test byte,0x20 的结果 bit7 恒为 0，故 SF=0、OF=0，
		//   jle(=ZF||SF!=OF) 退化成 jz。同理另外 4 处读点用的是 setg，
		//   也退化成「该位被置位」。原版逻辑是对的，不是 bug。
		//
		// ★ 谁能置这个位：全 exe 只有一处 SetFlag 实现
		//       0x59A450  mov edx,[ecx+0xAA18]
		//       0x59A456  mov eax,[esp+4]
		//       0x59A45A  or  edx,eax
		//       0x59A45C  mov [ecx+0xAA18],edx
		//       0x59A462  ret 4
		//   而它全 exe 只有一个调用点：
		//       0x95FB09  cmp  eax,0x320         ; 奖励类型 800
		//       0x95FB0E  jne  0x95FB1F
		//       0x95FB10  mov  ecx,[ebp-0x343B4] ; 奖励数值
		//       0x95FB17  lea  ecx,[esi-4]       ; this = 0xCB0DC0
		//       0x95FB1A  call 0x59A450          ; 置位
		//   这段在 opcode 512 的 handler 里（主分发表 0x963E38 第 512 项 -> 0x95FA1A），
		//   枚举名 INEGRATED_REWARD_GIVE_REWARD_OK = 512。
		//   旁证：分发表 506/507/508/509/511/512 与枚举
		//   ANNIVERSARY_OBJECT_ACTION_OK/FAILED、ADD_OBJECT_VALUE_OK、
		//   UNK_509、ANNIVERSARY_OBJECT_VALUE_OK、本项 完全一一对齐。
		//
		// ★ 512 的载荷格式（0x95FA1A 起逐条读出）：
		//       U32 sourceId                  ; 原样转给 UI，这里给 0
		//       U32 count
		//       count × 24 字节 RewardInfo:
		//         +0x00 I32 type              ; 200 / 500 / 700 / 800
		//         +0x04 I32 a                 ; 默认 -1
		//         +0x08 I32 value             ; 800 时 = 要 OR 进去的位掩码
		//         +0x0C I32 c                 ; 默认 -1
		//         +0x10 I32 f                 ; 默认 0xBF800000 (= -1.0f)
		//         +0x14 U8  flag              ; 默认 0
		//         +0x15..0x17 填充
		//   24 字节由两处独立确认：构造器 0x8DDC90 逐字段写默认值；
		//   容器追加 0x6D3040 用魔数 0x2AAAAAAB + sar edx,2 求除以 24。
		//
		//   各类型动作：
		//     0xC8 (200) -> 0x921A40(value)
		//     0x1F4(500) -> [singleton+0xAA2C] += value
		//     0x2BC(700) -> [singleton+0xAA28] += value
		//     0x320(800) -> SetFlag(value)      <-- 功能解锁位
		//
		//   也就是说：官方本来就是「任务/活动发奖励 -> 奖励类型 800 -> 解锁功能位」。
		//   服务端把这条补齐，图标就由游戏自己的逻辑点亮，不改 exe、不改 pkg。
		//
		// ★ 为什么【每次登录】都要发一次：
		//   512 除了置位，还会把奖励列表交给 UI 弹「获得奖励」窗
		//   （0x95FB74 call [edx+0x5E4]，参数 = sourceId + vector<RewardInfo>）。
		//   但门禁位本身活在客户端进程内存里（单例 0xCB0DC0 的 +0xAA18），
		//   客户端一退就清零，服务端没有任何东西能持久化它。
		//   所以粒度是「每条连接一次」（Session.BookRewardSent），
		//   而不是 v48 那种「每个账号一次」—— 后者会导致重登后图标又变灰。
		//
		// ★ FROZEN v54 -- 这条通路已验证可用，不再读 friendopt.ini。
		//
		//   v48..v53 是从 friendopt.ini 读 bookflag / questinfo 的，隐患是：
		//   这两个键一旦被误删、误改成 0/off/空，童话书就退回灰色，
		//   而且现场几乎看不出来（日志里只是少了一行 reward sent）。
		//   既然行为已经确认（v52 起「マイキャラクター」界面就点亮），
		//   就把值焊死在源码里，运行时可编辑的文件不再是这条通路的开关。
		//
		//   要改行为只能改这两个常量再重新编译 —— 这是故意的：
		//   「一次配错就整个功能消失」的开关不该留在 ini 里。
		// ==================================================================
		// 门禁字节 [+0xAA18] 要 OR 进去的位。0x20 = 童话书（反汇编实测）。
		private const uint BookUnlockFlag = 0x20u;

		// 点亮童话书的新手任务号：「テイルズブックの支給を受ける」= 100。
		private const int BookQuestNum = 100;

		// opcode 512 的正文：sourceId + count + count × 24 字节 RewardInfo。
		// 其余字段一律填构造器 0x8DDC90 的默认值，避免 UI 拿到未初始化数据。
		private static byte[] IntegratedRewardBody(uint sourceId, int type, int value)
		{
			TlWriter w = TlWriter.Bare(8 + 24);
			w.U32(sourceId);
			w.U32(1u);
			w.I32(type);
			w.I32(-1);
			w.I32(value);
			w.I32(-1);
			w.I32(unchecked((int)0xBF800000)); // -1.0f
			w.U8(0);
			w.U8(0);
			w.U8(0);
			w.U8(0);
			return w.Payload();
		}

		// ==================================================================
		// ★ v134 第 5 步 -- 一次性任务完成后下发「获得奖励」包（opcode 512）
		//
		// 为什么是 512：客户端的奖励回调是
		//     CTRNewQuestManager::onRecvInegratedRewardGiveRewardOK
		//   （字符串 0xB202D0，客户端自己把 Integrated 拼成 Inegrated）
		// 其分发入口在主分发表 0x963E38 第 512 项 = 0x95FA1A，
		// 与枚举 INEGRATED_REWARD_GIVE_REWARD_OK = 512 完全对齐。
		//
		// 载荷格式（0x95FA1A 起逐条读出，见 IntegratedRewardBody 上方注释）：
		//     U32 sourceId                  <- 原样转给 UI；这里用任务号，方便区分
		//     U32 count
		//     count × 24B RewardInfo
		// 奖励类型在 0x95FB09 处被逐个比较，其中 0x320(800) 会调 0x59A450
		// 往门禁字节 [0xCB0DC0+0xAA18] OR 位掩码。
		//
		// ★ 为什么这里不读奖励表：
		//   essennewquest 只有 (fdQuestNum, fdQuestType, fdQuestName, fdOrderType,
		//   fdOrderObjectNum, fdCompleteNPCNum, fdCanGiveUp) 七个字段，【没有任何
		//   奖励字段】；奖励定义在客户端 script\usp_newQuest_script_questReward.txt 里，
		//   服务端拿不到。所以 A 阶段只负责「让客户端弹出奖励并钉上完成」，
		//   真实道具入库留到 B 阶段（需要先补一张服务端奖励表）。
		// ==================================================================
		private static void SendQuestReward(NetworkStream stream, TlLink link, Session session, int questNum)
		{
			// 奖励类型 0x320(800) + 数值 0：走 SetFlag 分支但不置任何门禁位，
			// 作用是让客户端走完「获得奖励」回调（刷新任务管理器、把行钉成完成）。
			// 童话书那条特例仍由 SendBookUnlock 负责，不走这里，避免位掩码互相影响。
			byte[] body = IntegratedRewardBody((uint)questNum, 0x320, 0);
			Send(stream, link, new TlWriter((int)TlAgentPacket.INEGRATED_REWARD_GIVE_REWARD_OK)
				.Bytes(body).Payload());
			TlLog.Info("quest reward 512 user=" + (session.AccountId ?? 0)
				+ " quest=" + questNum + " type=0x320 value=0"
				+ " body=" + BitConverter.ToString(body).Replace("-", ""));
		}

		// ==================================================================
		// FROZEN v52 -- 静默点亮童话书门禁位（opcode 512 / 奖励类型 800）。
		//
		// ★ 为什么要提前到 myroom kind 5 就发：
		//   343（QUEST_INFO_REQ）是「进游戏大厅之后」才被客户端问的，
		//   实测时序：login 22:39:25 -> myroom kind 5 22:39:30 -> 343 22:39:41。
		//   也就是图标要等 11 秒、等大厅 UI 建好才变亮。
		//   而「マイキャラクター」界面（kind 5）在选角后 5 秒就来了，
		//   这时候客户端单例 0xCB0DC0 已经构造完成（懒初始化在登录早期就跑过），
		//   512 的 handler 0x95FA1A 能正常写 [+0xAA18]，所以提前发是安全的。
		//
		// ★ 为什么 343 那边还留着调用：
		//   有些登录路径（比如断线重连、直接跳大厅）可能不经过 kind 5，
		//   那边靠 session.BookRewardSent 兜底，同一连接不会重复发。
		//
		// ★ FROZEN v54 -- 不再有开关，见上方 BookUnlockFlag / BookQuestNum 的说明。
		// ==================================================================
		private static void SendBookUnlock(NetworkStream stream, TlLink link, Session session, string reason)
		{
			if (session.BookRewardSent)
			{
				// 同一连接已经发过（比如 kind 5 已经点亮，343 又来问一次）
				return;
			}
			session.BookRewardSent = true;
			byte[] rewardBody = IntegratedRewardBody(0u, 0x320, unchecked((int)BookUnlockFlag));
			Send(stream, link, new TlWriter((int)TlAgentPacket.INEGRATED_REWARD_GIVE_REWARD_OK)
				.Bytes(rewardBody).Payload());
			TlLog.Info("talesbook unlock reward sent flag=0x" + BookUnlockFlag.ToString("X")
				+ " account=" + (session.AccountId ?? 0)
				+ " via=" + reason
				+ " body=" + BitConverter.ToString(rewardBody).Replace("-", ""));
		}

		// The TalesBook row keeps its fixed position so the V68 unlock check still
		// finds it, but its state uses the same wire encoding as every other row:
		// 4 = completed, 1 = accepted. V68 sent 2 here, which the client does not
		// treat as "done" (v71 corrected this on the quest-state branch).
		// ==================================================================
		// FROZEN v79 -- 344 / 362 quest-state body.
		//
		// Wire state encoding, read straight out of the client's own mapper
		// 0x5C2750 (reached from 0x5C6C00's jump table):
		//
		//     wire 1 -> internal 2 = 受注中   (what 371 onRecvStartNewQuestOK writes)
		//     wire 2 -> internal 4 = 放棄済み (what onRecvGiveUpNewQuestOK writes)
		//     wire 3 -> internal 3 = 遂行中   (v135 确认，非「?」)
		//     wire 4 -> internal 5 = 完了     (what 380 onRecvCompleteNewQuestOK writes)
		//     other  -> 0 = 未受注, and the client REMOVES the row
		//
		// ★ V68 sent 2 for the book row thinking "2 = completed". That is
		//   actually 放棄済み, so the client treated the quest as abandoned,
		//   put it back on the NPC, and auto-issued start quest 1 after every
		//   login. 4 is the correct "done" value and is used for every row.
		//
		// ★ NEVER answer a state restore with opcode 374. Its generated name
		//   GIVE_UP_NEW_QUEST_OK is accurate: pushing it makes the client pop
		//   the abandon-quest dialog and drop the row. Verified by live test.
		//
		// ★ Do not push state from ENTER_WORLD either. That handler runs before
		//   the client builds its quest manager, so the packets are parsed into
		//   nothing.
		//
		// ★ v135 更正：状态【不是】只在 343 交付。361->362 才是客户端
		//   quest manager 建好后自己发来的状态查询，行宽修正后它能一次
		//   交付完整状态，与是否进主公园无关。见 NewQuestStateBody 上方。
		// ==================================================================
		// ==================================================================
		// ==================================================================
		// ★ v137 -- 单任务种子包（配合 362 使用，不替代它）
		//
		// 背景见 361 分支：362 的每一行会被 0x5CB578 的「本地已知」判定挡住，
		// 对空 quest manager 无效。这两个包不经过该判定：
		//   380 -> 0x95E699 -> [edx+0x1FC] -> 0x5C71A0 (find-or-INSERT, 写 5)
		//   371 -> 0x95E49C -> [edx+0x1DC] -> onRecvStartNewQuestOK (接取链路)
		//
		// 只发「有状态」的行（wire != 0），童话书那条固定行不在此列
		// （它由 344 的固定行 + SendBookUnlock 的 512 负责）。
		// ==================================================================
		private static int PushQuestSeeds(NetworkStream stream, TlLink link, List<TlQuestState> rows)
		{
			int pushed = 0;
			foreach (TlQuestState row in rows)
			{
				if (row.QuestNum <= 0 || row.QuestNum == BookQuestNum) continue;
				int wire = QuestPhase.WireOf(row.Phase);
				if (wire == 0) continue;
				if (row.Phase == QuestPhase.Completed)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.COMPLETE_NEW_QUEST_OK)
						.U32((uint)row.QuestNum).Payload());
				}
				else
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK)
						.U32((uint)row.QuestNum).Payload());
				}
				pushed++;
			}
			return pushed;
		}

		// ==================================================================
		// ★ v135 -- 344 与 362 是两种不同的包，行宽不同，不能共用一个函数
		//
		// 反汇编实证（trgame.exe md5 0ed742de）：
		//
		//   344 的 applier 内部 0x95DE2E 调 0x921480：
		//       0x921480  8B 54 24 04    mov edx,[esp+4]
		//       0x921484  8B 01          mov eax,[ecx]
		//       0x921486  6A 18          push 0x18          <-- 24 字节
		//       0x921488  52             push edx
		//       0x921489  FF 50 0C       call [eax+0xc]
		//     每行 24 字节（6 个 dword），与旧实现一致。
		//
		//   362 的 applier 内部 0x95E243 调 0x921490：
		//       0x921490  8B 54 24 04    mov edx,[esp+4]
		//       0x921494  8B 01          mov eax,[ecx]
		//       0x921496  6A 10          push 0x10          <-- 16 字节
		//       0x921498  52             push edx
		//       0x921499  FF 50 0C       call [eax+0xc]
		//     每行 16 字节（4 个 dword）。旧实现按 24 字节发，
		//     从第二行起全部错位 —— 这就是必须靠 343 逐条补登的根因。
		//
		//   362 的行字段偏移由 applier 0x5CB530 逐条读出：
		//       0x5CB550  mov  esi,[edi+0x10]     ; 树键 = questNum
		//       0x5CB553  lea  ecx,[edi+0x18]     ; body 起点
		//       0x5CB556  mov  edx,[ecx+0x00]     ; +0x00
		//       0x5CB558  mov  ebx,[ecx+0x04]     ; +0x04 ★ 状态
		//       0x5CB55B  mov  eax,[ecx+0x08]     ; +0x08
		//       0x5CB55E  mov  ecx,[ecx+0x0C]     ; +0x0C
		//       0x5CB58B  cmp  ebx,1              ; 用 +0x04 与 1 比较
		//       0x5CB619  push ebx
		//       0x5CB61D  call 0x5C6C00           ; setNewQuestState(q, +0x04)
		//   而 0x5C6C00 内部自带 wire->internal 映射（0x5C6C14 jmp [ecx*4+0x5C6ccc]，
		//   目标 0x5C6C1B/22/29/30 分别 mov eax,2/4/3/5），
		//   所以 +0x04 收的是 wire 值（1=受注中 3=遂行中 4=完了），不是内部值。
		//
		//   跨版本复核（同一对读取原语的字节模式在三个独立版本中一致）：
		//     Talesland - 複製  0ed742de  read4=0x920270  read16=0x921490
		//     TR_HK / TR2012  d84591f4  read4=0x411770  read16=0x414b80
		//     TR2012_CN       78479824  read4=0xa38210  read16=0xa381e0
		// ==================================================================

		// 344 GET_QUEST_INFO_EX_OK：24 字节行（6 dword）
		private static byte[] QuestInfoBody(List<TlQuestState> rows)
		{
			// ★ 先筛出真正要写的行，再按实际条数写 count。
			//   旧写法用「排除童话书后的行数 + 1」算 count，但循环里又会
			//   跳过 wire==0 的行，declared count > 实际行数，
			//   客户端按 count 读会越界拿到垃圾行。这里改成两遍：先过滤再写。
			List<TlQuestState> list = rows.FindAll(
				row => row.QuestNum != BookQuestNum && QuestPhase.WireOf(row.Phase) != 0);
			int count = list.Count + 1; // +1 = 童话书固定行
			TlWriter w = TlWriter.Bare(4 + count * 24).U32(count);
			// 童话书固定行：questNum=100, type=1, 0, state=4(完了), 0, 0
			w.U32(BookQuestNum).U32(1).U32(0).U32(4).U32(0).U32(0);
			foreach (TlQuestState row in list)
			{
				w.U32(row.QuestNum).U32(Math.Max(1, row.QuestType)).U32(0)
					.U32((uint)QuestPhase.WireOf(row.Phase)).U32(0).U32(0);
			}
			return w.Payload();
		}

		// 362 GET_NEW_QUEST_STATE_OK：16 字节行（4 dword），状态在 +0x04
		private static byte[] NewQuestStateBody(List<TlQuestState> rows)
		{
			List<TlQuestState> list = rows.FindAll(
				row => row.QuestNum != BookQuestNum && QuestPhase.WireOf(row.Phase) != 0);
			TlWriter w = TlWriter.Bare(4 + list.Count * 16).U32(list.Count);
			foreach (TlQuestState row in list)
			{
				w.U32(row.QuestNum)
					.U32((uint)QuestPhase.WireOf(row.Phase))
					.U32(0)
					.U32(0);
			}
			return w.Payload();
		}

		// ==================================================================
		// ★ v135 -- 补登机制已整体移除，不要再加回来。
		//
		// v80..v134 的做法是：登录后不依赖整表，改为在 343（进主公园）时
		// 逐条推 374/380/371 来「补登」状态。它存在的前提是「整表包不可用」，
		// 而这个前提是错的 —— 真正的原因是行宽不匹配：
		//
		//   362 的 applier 0x95E243 走 0x921490 -> push 0x10，每行 16 字节；
		//   而旧代码用同一个函数给 361 回了 24 字节行，从第二行起全部错位。
		//
		// 现在 362 用 NewQuestStateBody（16 字节行、状态在 +0x04），
		// 344 用 QuestInfoBody（24 字节行），客户端在 quest manager 建好后
		// 自己问 361 就能拿到完整状态，与玩家是否走进主公园无关。
		// ==================================================================


		// ------------------------------------------------------------------
		// Farm profile state.
		//
		// There is no farm table in talesland_db, and the client keeps its own
		// copy of the farm name / public flag / talking flag (it caches the name
		// at [esi+0xa8e4] and the public flag at [esi+0xa92c]).  Those values are
		// only refreshed when the server echoes them back, so the rename (720),
		// password (722) and talking-farm (724) commands are useless unless the
		// server remembers them.  The state is mirrored to farmstate.ini next to
		// AgentServer.exe so a rename survives a restart.
		// ------------------------------------------------------------------
		private static readonly Dictionary<int, string> FarmNames = new Dictionary<int, string>();
		private static readonly Dictionary<int, bool> FarmPublicFlags = new Dictionary<int, bool>();
		private static readonly Dictionary<int, bool> FarmTalkingFlags = new Dictionary<int, bool>();
		private static readonly Dictionary<int, int> FarmMaxUsers = new Dictionary<int, int>();
		// Creation time per farm, unix milliseconds. The retail game has no
		// farm rental at all - the date the farm window shows is the day the
		// farm was MADE, and it never changes. It used to be recomputed as
		// now+N days on every login, which is why the date kept moving.
		private static readonly Dictionary<int, ulong> FarmCreated = new Dictionary<int, ulong>();
		private static readonly object FarmStateLock = new object();
		private static bool _farmStateLoaded;
		private static string _farmStatePath;

		private static string FarmStatePath
		{
			get
			{
				if (_farmStatePath == null)
				{
					_farmStatePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "farmstate.ini");
				}
				return _farmStatePath;
			}
		}

		// ------------------------------------------------------------------
		// Farm items placed through op 29, mirrored to farmitems.ini.
		//
		// The client sends the FULL list of objects it currently holds in the
		// farm (op 29: u32 count + count * u32 itemDescNum), so every request
		// replaces the stored list rather than appending to it. Without this
		// file a purchase was gone after a server restart - which is exactly
		// what "買った物が保存されない" looked like.
		//
		// friendopt.ini:  farmitems=1 (default) replay the list on farm entry
		//                 farmitems=0 store only, never push it
		// The replay is behind a switch because the 48-byte record shape is
		// still partly inferred; storing is harmless either way.
		// ------------------------------------------------------------------
		private static readonly Dictionary<int, List<int>> FarmItems = new Dictionary<int, List<int>>();
		private static readonly object FarmItemsLock = new object();
		// v144 -- 农场摆设（地图物件）完整 80 字节记录，客户端向量 [esi+0xA970] 的元素。
		// 与 FarmItems 分开：FarmItems 是「买了什么」（仓库），这里是「摆在哪」（地图）。
		private static readonly Dictionary<int, List<byte[]>> FarmMapRows = new Dictionary<int, List<byte[]>>();
		private static bool _farmMapRowsLoaded;

		private static string _farmItemsPath;
		private static bool _farmItemsLoaded;

		private static string FarmItemsPath
		{
			get
			{
				if (_farmItemsPath == null)
				{
					_farmItemsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "farmitems.ini");
				}
				return _farmItemsPath;
			}
		}

		private static void EnsureFarmItems()
		{
			if (_farmItemsLoaded)
			{
				return;
			}
			lock (FarmItemsLock)
			{
				if (_farmItemsLoaded)
				{
					return;
				}
				_farmItemsLoaded = true;
				try
				{
					string path = FarmItemsPath;
					// v59: 文件不存在也不能 return —— 关掉 ini 之后还要从
					// tbluserfarmitem 里把佈置物件读回来。
					string[] iniLines = File.Exists(path) ? File.ReadAllLines(path) : new string[0];
					foreach (string raw in iniLines)
					{
						string line = raw.Trim();
						if (line.Length == 0 || line[0] == '#')
						{
							continue;
						}
						int eq = line.IndexOf('=');
						if (eq <= 0)
						{
							continue;
						}
						int id;
						if (!int.TryParse(line.Substring(0, eq).Trim(), out id) || id <= 0)
						{
							continue;
						}
						List<int> items = new List<int>();
						foreach (string part in line.Substring(eq + 1).Split(','))
						{
							int v;
							if (int.TryParse(part.Trim(), out v) && v > 0)
							{
								items.Add(v);
							}
						}
						FarmItems[id] = items;
					}
				}
				catch (Exception ex)
				{
					TlLog.Warn("farm items load failed: " + ex.Message);
				}
			}
			// v59 -- ini 读完再去数据库对齐（DB 优先，空库时把 ini 迁移上去）。
			LoadFarmItemsFromDb();
		}

		private static void LoadFarmItemsFromDb()
		{
			if (Database == null)
			{
				return;
			}
			try
			{
				Database.EnsureFarmItemSchema();
				long rows = Database.FarmItemRowCount();
				if (rows > 0)
				{
					Dictionary<int, List<int>> db = Database.LoadFarmItems();
					lock (FarmItemsLock)
					{
						FarmItems.Clear();
						foreach (KeyValuePair<int, List<int>> kv in db)
						{
							FarmItems[kv.Key] = kv.Value;
						}
					}
					TlLog.Info("farm items: db rows=" + rows + " (authoritative, ini ignored)");
					// v145 -- 启动时给「有道具但没有摆设记录」的农场补坐标。
					// 老数据（v144 之前）只有 fdItemDescNum，没有 fdRaw；
					// 不补的话玩家重进农场依旧是空地图。
					List<int> farmIds = new List<int>(FarmItems.Keys);
					foreach (int fid in farmIds)
					{
						EnsureFarmMapRowsForFarm(fid);
					}
					return;
				}
				List<KeyValuePair<int, List<int>>> snap = new List<KeyValuePair<int, List<int>>>();
				lock (FarmItemsLock)
				{
					foreach (KeyValuePair<int, List<int>> row in FarmItems)
					{
						snap.Add(new KeyValuePair<int, List<int>>(row.Key, new List<int>(row.Value)));
					}
				}
				foreach (KeyValuePair<int, List<int>> row in snap)
				{
					Database.ReplaceFarmItems(row.Key, row.Value);
				}
				if (snap.Count > 0)
				{
					TlLog.Info("farmitems.ini migrated to tbluserfarmitem: " + snap.Count + " farm(s)");
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm items db failed: " + ex.Message);
			}
		}

		private static void SaveFarmItems()
		{
			// v59 -- 除了写 ini，还要同步进 tbluserfarmitem。
			List<KeyValuePair<int, List<int>>> snap = new List<KeyValuePair<int, List<int>>>();
			try
			{
				lock (FarmItemsLock)
				{
					List<string> lines = new List<string>();
					lines.Add("# TalesLand farm items, id=itemDesc,itemDesc,...");
					foreach (KeyValuePair<int, List<int>> row in FarmItems)
					{
						// 先记进快照（空列表也要记，这样数据库里会被清空）
						snap.Add(new KeyValuePair<int, List<int>>(
							row.Key, row.Value == null ? new List<int>() : new List<int>(row.Value)));
						if (row.Value == null || row.Value.Count == 0)
						{
							continue;
						}
						lines.Add(row.Key + "=" + string.Join(",", row.Value.ConvertAll(v => v.ToString()).ToArray()));
					}
					File.WriteAllLines(FarmItemsPath, lines.ToArray());
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm items save failed: " + ex.Message);
			}
			if (Database != null && snap.Count > 0)
			{
				try
				{
					foreach (KeyValuePair<int, List<int>> row in snap)
					{
						Database.ReplaceFarmItems(row.Key, row.Value);
					}
				}
				catch (Exception ex)
				{
					TlLog.Warn("farm items db save failed: " + ex.Message);
				}
			}
		}

		private static void SetFarmItemsOf(int farmId, List<int> items)
		{
			if (farmId <= 0)
			{
				return;
			}
			EnsureFarmItems();
			lock (FarmItemsLock)
			{
				FarmItems[farmId] = items == null ? new List<int>() : new List<int>(items);
			}
			SaveFarmItems();
		}

		// ==================================================================
		// v144 -- 农场摆设（地图物件）持久化。
		//
		// 客户端「摆好一件东西」时会发 op94（写包器 0x938F80，内部 opcode 0x5E），
		// 但真正的摆设数据是 op38 下发的 80 字节记录，客户端 0x9512C0：
		//   0x9512CC vtbl+0xC u32          -> count
		//   0x9512EA 0x907C10               -> 在栈上构造 80 字节记录（清零）
		//   0x9512FE vtbl+0xC 0x50          -> 原样吞 80 字节
		//   0x95130B 0x943870(&[esi+0xA970])-> push_back（0x939A00 rep movsd ecx=0x14）
		// 而 op35（0x9512B0 -> 0x5BD900）只做一件事：把 [esi+0xA970] 清空。
		//
		// 这解释了用户报的两个现象：
		//   [2] 摆设后离开农场就消失 —— 服务端 op34 回的是 op35（清空），
		//       而且从来没有把摆设写进库，重进自然空。
		//   [3] 其他玩家看不到农场主的摆设 —— 服务端只在 op29（自己买）时
		//       回给本人 op30，从不向同房间广播，访客侧永远是空的。
		// ==================================================================
		private static void EnsureFarmMapRows()
		{
			if (_farmMapRowsLoaded)
			{
				return;
			}
			lock (FarmItemsLock)
			{
				if (_farmMapRowsLoaded)
				{
					return;
				}
				_farmMapRowsLoaded = true;
			}
			if (Database == null)
			{
				return;
			}
			try
			{
				Dictionary<int, List<byte[]>> db = Database.LoadFarmMapRows();
				lock (FarmItemsLock)
				{
					FarmMapRows.Clear();
					foreach (KeyValuePair<int, List<byte[]>> kv in db)
					{
						FarmMapRows[kv.Key] = kv.Value;
					}
				}
				int total = 0;
				foreach (KeyValuePair<int, List<byte[]>> kv in db)
				{
					total += kv.Value.Count;
				}
				TlLog.Info("farm map rows: db farms=" + db.Count + " rows=" + total);
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm map rows load failed: " + ex.Message);
			}
		}

		private static List<byte[]> FarmMapRowsOf(int farmId)
		{
			EnsureFarmMapRows();
			lock (FarmItemsLock)
			{
				List<byte[]> v;
				if (FarmMapRows.TryGetValue(farmId, out v) && v != null)
				{
					List<byte[]> copy = new List<byte[]>(v.Count);
					for (int i = 0; i < v.Count; i++)
					{
						if (v[i] != null && v[i].Length == TlDb.FarmMapRowSize)
						{
							copy.Add(v[i]);
						}
					}
					return copy;
				}
			}
			return new List<byte[]>();
		}

		private static void SetFarmMapRowsOf(int farmId, List<byte[]> rows)
		{
			if (farmId <= 0)
			{
				return;
			}
			EnsureFarmMapRows();
			List<byte[]> clean = new List<byte[]>();
			if (rows != null)
			{
				for (int i = 0; i < rows.Count; i++)
				{
					if (rows[i] != null && rows[i].Length == TlDb.FarmMapRowSize)
					{
						clean.Add(rows[i]);
					}
				}
			}
			lock (FarmItemsLock)
			{
				FarmMapRows[farmId] = clean;
			}
			if (Database != null)
			{
				try
				{
					Database.ReplaceFarmMapRows(farmId, clean);
				}
				catch (Exception ex)
				{
					TlLog.Warn("farm map rows save failed: " + ex.Message);
				}
			}
		}

		/// <summary>
		/// op39 body（FARM_GET_FARM_MAP_INFO 段）。客户端 0x95131E 精确读三个 U32：
		///   0x95132E vtbl+0xC 4 -> [esp+0x18] = result
		///   0x951345 vtbl+0xC 4 -> [esp+0x40] = farmUnique
		///   0x951354 vtbl+0xC 4 -> [esp+0x30] = mapType
		///   0x951357 cmp [esp+0x10],edi   ; edi==0，比较的是 result
		///   0x95135B jne 0x95139E         ; result!=0 -> 走失败分支，不渲染摆设
		///   0x951361 cmp farmUnique,[esi+0xA8D8]  ; 与自己 myFarm 比对
		///   0x951369 mov [esi+0xA8DC],mapType
		///   0x951375 call 0x93ADE0         ; 刷新
		///   0x951393 call vtable+0x688(farmUnique, mapType, &vec)
		///
		/// v145 -- 以前发的是 4 个 U32 且首字段为 farm 号，客户端把 farm 号当
		/// result 判定为非 0 直接跳失败分支，摆设永远不显示。这里改成严格 3 个
		/// U32，result 恒为 0。
		/// </summary>
		private static byte[] FarmMapInfoBody(int farmUnique)
		{
			// v146 -- mapType 必须是有效地图类型。
			//
			// 原来这里恒发 0。但 tblgamefarminfo.fdFarmtypeNum 的范围是 1..12，
			// 而 tbluserfarm.fdMapType 里两个农场都存的是 0（无效值）。
			// 客户端 0x951369 把 mapType 写进 [esi+0xA8DC] 之后立刻
			// call vtable+0x688 重建农场地图 —— 传 0 等于「没有合法地图」，
			// 客户端每次都要重新装载默认地图，表现就是：
			//   进/出农场商店、农场仓库都要跑一次 LOADING。
			// 现在按 farmUnique 查真实 mapType，查不到/非法一律回落到 1
			// （tblgamefarminfo 第 1 行 = 日本基本地形 50x50）。
			int mapType = 1;
			if (Database != null)
			{
				try
				{
					int t = Database.FarmMapTypeOf(farmUnique);
					if (t >= 1)
					{
						mapType = t;
					}
				}
				catch (Exception ex)
				{
					TlLog.Warn("farm map type lookup failed farm=" + farmUnique + ": " + ex.Message);
				}
			}
			TlWriter w = TlWriter.Bare(16);
			w.U32(0);                       // result = 0（成功）
			w.U32((uint)farmUnique);        // farmUnique
			w.U32((uint)mapType);           // mapType，必须是 1..12 的合法值
			return w.Payload();
		}

		/// <summary>
		/// v145 -- 下发一个农场的完整摆设快照：op38（数据）+ op39（渲染指令）。
		/// 这两条必须成对，只发 op38 客户端只是往向量里 push，不会重画地图。
		///
		/// v146 -- 新增 withInfo 开关。
		///   op39 会让客户端 0x951369 写 [esi+0xA8DC] 并 call vtable+0x688
		///   重建农场地图。而 op34 本身**就是**客户端在重载地图时发的请求，
		///   它自己已经在重建了；这时再回 op39 等于让它再重建一次 ——
		///   叠加起来就是「进/出农场商店、农场仓库都要跑 LOADING」。
		///   所以：
		///     · op34（客户端主动重载）→ 只回 op38 数据，不回 op39
		///     · 进农场 / 真实摆放 / 访客同步 → op38 + op39（需要主动刷新）
		/// </summary>
		private static void SendFarmMapSnapshot(NetworkStream stream, TlLink link,
			int farmId, List<byte[]> rows, bool withInfo)
		{
			Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_38, FarmMapRowsBody(rows)));
			if (withInfo)
			{
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_MAP_INFO_FAILED,
					FarmMapInfoBody(farmId)));
			}
		}

		private static void SendFarmMapSnapshot(NetworkStream stream, TlLink link,
			int farmId, List<byte[]> rows)
		{
			SendFarmMapSnapshot(stream, link, farmId, rows, true);
		}

		// op38 body：u32 count + count * 80 字节原样记录。
		private static byte[] FarmMapRowsBody(List<byte[]> rows)
		{
			int n = rows == null ? 0 : rows.Count;
			TlWriter w = TlWriter.Bare(4 + n * TlDb.FarmMapRowSize);
			w.U32((uint)n);
			for (int i = 0; i < n; i++)
			{
				w.Bytes(rows[i]);
			}
			return w.Payload();
		}

		// ==================================================================
		// v145 -- 服务端权威的 80 字节摆设记录生成。
		//
		// 决定性取证（本轮）：
		//   ① 所有历史日志里，农场请求（FARMREQ 333）的 body 长度最大只有
		//      17 字节，从未出现过 80 / 32 字节的记录 —— 客户端从不上报坐标。
		//   ② 客户端把 80 字节记录 push 进 [esi+0xA970] 的全部 4 个调用点
		//      （0x95130B / 0x951418 / 0x952968 / 0x957CA2）都在**收包**处理器里，
		//      没有一个是「本地摆放 -> 本地构造」。0x952968 那条走的是
		//      [esi+0xA960] 另一个向量，同样是 vtbl+0xC 读 0x50 字节网络数据。
		//   ③ op94 的写包器 0x938F80 唯一调用点 0x6619F8，body 只有
		//      [edi+0x14] = 一个 itemDescNum。
		// 结论：客户端摆放后等的是服务端下发的坐标，服务端不发就等于没摆。
		// 因此服务端必须自己排格子。
		//
		// 80 字节布局（由构造器 0x907C10 的逐字段清零模式反推，与参考实现
		// AgentServer.Structuring.Farm/FarmMapInfo.cs 字段顺序完全吻合）：
		//   +0x00 i64 FarmItemID
		//   +0x08 i32 ItemDescNum
		//   +0x0C i32           （构造器按 dword 清零）
		//   +0x10 u8  CellPosX      ┐
		//   +0x11 u8  CellPosY      │ 构造器 0x907C1C..0x907C34 连续清零
		//   +0x12 u8  CellPosZ      │ 0x10..0x18 共 9 个字节 —— 正好是
		//   +0x13 u8  CellWidth     │ Cell 的 5 个 + Block 的 4 个
		//   +0x14 u8  CellHeight    │
		//   +0x15 u8  BlockPosX     │
		//   +0x16 u8  BlockPosY     │
		//   +0x17 u8  BlockWidth    │
		//   +0x18 u8  BlockHeight   ┘
		//   +0x1C u8  RotateType （按 dword 清）
		//   +0x20 f32 Angle      （按 dword 清）
		//   +0x24 i32 Exp
		//   +0x28 i32 View
		//   +0x2C i32 ModifyType
		//   +0x30..+0x50 其余清零
		// ==================================================================
		private static byte[] BuildFarmMapRow(long farmItemId, int itemDescNum,
			int cellX, int cellY, int cellW, int cellH, int rotate)
		{
			byte[] raw = new byte[TlDb.FarmMapRowSize];
			BitConverter.GetBytes(farmItemId).CopyTo(raw, 0x00);
			BitConverter.GetBytes(itemDescNum).CopyTo(raw, 0x08);
			raw[0x10] = (byte)Math.Max(0, Math.Min(255, cellX));
			raw[0x11] = (byte)Math.Max(0, Math.Min(255, cellY));
			raw[0x12] = 0;
			raw[0x13] = (byte)Math.Max(1, Math.Min(255, cellW));
			raw[0x14] = (byte)Math.Max(1, Math.Min(255, cellH));
			raw[0x15] = (byte)Math.Max(0, Math.Min(255, cellX));
			raw[0x16] = (byte)Math.Max(0, Math.Min(255, cellY));
			raw[0x17] = (byte)Math.Max(1, Math.Min(255, cellW));
			raw[0x18] = (byte)Math.Max(1, Math.Min(255, cellH));
			raw[0x1C] = (byte)(rotate & 0x03);
			BitConverter.GetBytes(0f).CopyTo(raw, 0x20);
			return raw;
		}

		/// <summary>
		/// 从一行 80 字节记录里取出它占的格子区域，用来给下一件东西让位。
		/// </summary>
		private static void FarmMapRowCells(byte[] raw, out int x, out int y, out int w, out int h)
		{
			x = 0;
			y = 0;
			w = 1;
			h = 1;
			if (raw == null || raw.Length < 0x19)
			{
				return;
			}
			x = raw[0x10];
			y = raw[0x11];
			w = raw[0x13];
			h = raw[0x14];
			if (w <= 0)
			{
				w = 1;
			}
			if (h <= 0)
			{
				h = 1;
			}
		}

		/// <summary>
		/// 在已占用格子里找一块能放下 w×h 的空地（首次适配，从上到下、从左到右）。
		/// 找不到就回 (-1,-1)，调用方退化到「顺次铺开」避免记录丢弃。
		/// </summary>
		private static bool FarmFindFreeCells(List<byte[]> rows, int gridW, int gridH,
			int w, int h, out int foundX, out int foundY)
		{
			foundX = -1;
			foundY = -1;
			if (gridW <= 0)
			{
				gridW = 50;
			}
			if (gridH <= 0)
			{
				gridH = 50;
			}
			// 布尔占用表（50x50 很小，直接开）
			bool[,] used = new bool[gridW, gridH];
			if (rows != null)
			{
				for (int i = 0; i < rows.Count; i++)
				{
					int ox, oy, ow, oh;
					FarmMapRowCells(rows[i], out ox, out oy, out ow, out oh);
					for (int dx = 0; dx < ow; dx++)
					{
						for (int dy = 0; dy < oh; dy++)
						{
							int px = ox + dx;
							int py = oy + dy;
							if (px >= 0 && px < gridW && py >= 0 && py < gridH)
							{
								used[px, py] = true;
							}
						}
					}
				}
			}
			int maxX = gridW - w;
			int maxY = gridH - h;
			for (int y = 0; y <= maxY; y++)
			{
				for (int x = 0; x <= maxX; x++)
				{
					bool ok = true;
					for (int dx = 0; dx < w && ok; dx++)
					{
						for (int dy = 0; dy < h; dy++)
						{
							if (used[x + dx, y + dy])
							{
								ok = false;
								break;
							}
						}
					}
					if (ok)
					{
						foundX = x;
						foundY = y;
						return true;
					}
				}
			}
			return false;
		}

		/// <summary>
		/// v145 -- 把一件道具「摆到农场上」，返回新生成的 80 字节记录。
		/// 已有记录里的同一 itemDescNum 视为「已经摆过」，直接回它原有的记录，
		/// 避免玩家重复点摆放把同一件东西摆出很多份。
		/// </summary>
		private static byte[] FarmPlaceOne(int farmId, List<byte[]> rows, int itemDescNum)
		{
			int before = rows.Count;
			for (int i = 0; i < before; i++)
			{
				byte[] e = rows[i];
				if (e != null && e.Length == TlDb.FarmMapRowSize
					&& BitConverter.ToInt32(e, 0x08) == itemDescNum)
				{
					TlLog.Info("farm place item=" + itemDescNum + " already at cell("
						+ e[0x10] + "," + e[0x11] + ") rows=" + before);
					return e;
				}
			}
			int cellW = 1;
			int cellH = 1;
			if (Database != null)
			{
				Database.FarmItemCellSize(itemDescNum, out cellW, out cellH);
			}
			int gridW = 50;
			int gridH = 50;
			if (Database != null)
			{
				Database.FarmMapGridSize(farmId, out gridW, out gridH);
			}
			int px;
			int py;
			if (!FarmFindFreeCells(rows, gridW, gridH, cellW, cellH, out px, out py))
			{
				// 挤满了：退化成按序从左上铺开，保证这件东西不会凭空消失。
				px = (before * cellW) % Math.Max(1, gridW);
				py = ((before * cellW) / Math.Max(1, gridW)) % Math.Max(1, gridH);
			}
			// FarmItemID 在客户端是 std::map 的 key，必须唯一。
			long nextId = 1;
			for (int i = 0; i < before; i++)
			{
				byte[] e = rows[i];
				if (e == null || e.Length != TlDb.FarmMapRowSize)
				{
					continue;
				}
				long id = BitConverter.ToInt64(e, 0x00);
				if (id >= nextId)
				{
					nextId = id + 1;
				}
			}
			byte[] made = BuildFarmMapRow(nextId, itemDescNum, px, py, cellW, cellH, 0);
			TlLog.Info("farm place item=" + itemDescNum + " -> cell(" + px + "," + py
				+ ") size=" + cellW + "x" + cellH + " id=" + nextId
				+ " rows=" + (before + 1) + "/" + gridW + "x" + gridH);
			return made;
		}

		/// <summary>
		/// v145 -- 把农场里所有「有道具但还没有摆设记录」的东西补上坐标。
		/// 这是「摆设完离开农场就没了」对**老数据**的兜底：库里只有
		/// fdItemDescNum 没有 fdRaw 的那些行，进农场时按顺序铺到空地上。
		/// </summary>
		private static void EnsureFarmMapRowsForFarm(int farmId)
		{
			if (farmId <= 0 || Database == null)
			{
				return;
			}
			List<int> owned = FarmItemsOf(farmId);
			if (owned.Count == 0)
			{
				return;
			}
			List<byte[]> rows = FarmMapRowsOf(farmId);
			int added = 0;
			for (int i = 0; i < owned.Count; i++)
			{
				int item = owned[i];
				if (item <= 0)
				{
					continue;
				}
				bool have = false;
				for (int k = 0; k < rows.Count; k++)
				{
					byte[] e = rows[k];
					if (e != null && e.Length == TlDb.FarmMapRowSize
						&& BitConverter.ToInt32(e, 0x08) == item)
					{
						have = true;
						break;
					}
				}
				if (have)
				{
					continue;
				}
				rows.Add(FarmPlaceOne(farmId, rows, item));
				added++;
			}
			if (added > 0)
			{
				SetFarmMapRowsOf(farmId, rows);
				TlLog.Info("farm map rows backfill farm=" + farmId + " added=" + added
					+ " total=" + rows.Count);
			}
		}

		private static List<int> FarmItemsOf(int farmId)
		{
			EnsureFarmItems();
			lock (FarmItemsLock)
			{
				List<int> v;
				if (FarmItems.TryGetValue(farmId, out v) && v != null)
				{
					// v63 -- 只回正数。实测日志里出现过一整行全 0 的 48 字节记录
					// （farm item list row ... hex=02-00-00-00 <1616> <00 x48>），
					// 那是历史数据里混进了一个 0 号 itemDescNum。客户端拿到
					// itemDesc=0 的行会去查表，查不到就把整份列表丢掉 ——
					// 表现就是「倉庫格子全空、但服务端说 rows=2」。
					List<int> clean = new List<int>(v.Count);
					for (int i = 0; i < v.Count; i++)
					{
						if (v[i] > 0)
						{
							clean.Add(v[i]);
						}
					}
					return clean;
				}
			}
			return new List<int>();
		}

		/// <summary>
		/// op 27 / op 30 body: u32 count + count * 48-byte record. The record is
		/// seeded the way the client's own default constructor (0x75F190) does
		/// it -- five -1 words at +0x00..+0x10, zeros at +0x18..+0x2C -- and the
		/// item description goes into slot 0.
		///
		/// v38: the id is ALSO written to +0x08. 0x75F1C0 (the client's own
		/// "is this the row I want" helper) does `cmp [ecx+8], [edx]` and sets
		/// the bool at +0x0C on a match, so +0x08 is the record's KEY field.
		/// With it left at -1 the list had no key to match and rendered empty
		/// even though the row was there. +0x00 is kept as well because it is
		/// the field the client's own list builder copies into the model.
		/// </summary>
		private static byte[] FarmItemListBody(List<int> ids)
		{
			int rows;
			return FarmItemListBody(ids, out rows);
		}

		/// <summary>
		/// op 27 / op 30 body: u32 count + count * 48-byte record.
		///
		/// 48-byte layout, confirmed against the client's own row constructor
		/// (0x75F190) and its map merge (0x762AA0, `rep movsd ecx=0xC`):
		///   +0x00 i64 FarmItemID       std::map key; 0x762AA0 compares this u64
		///   +0x08 i32 ItemDescNum      what 0x760720 returns for an id
		///   +0x0C i32 -1               cell position, "not placed" sentinel
		///   +0x10 i32 -1               cell size,     "not placed" sentinel
		///   +0x14 i32 559370416        see below
		///   +0x18 i64 ExpireDateTime   what 0x760810 returns; the warehouse
		///                              list sorts on it (0x7FCCA0 comparator)
		///   +0x20..+0x2C  four zero dwords
		///
		/// The +0x14 dword is what the original server wrote here. The client
		/// does **not** validate it -- 0x762AA0 copies all 48 bytes verbatim
		/// into the map -- but it is kept so these records stay byte-identical
		/// to the build that was verified working.
		///
		/// `rows` reports how many records actually went out after the zero
		/// filter. op 28 must declare exactly this number; see the op 25
		/// handler for why.
		/// </summary>
		private static byte[] FarmItemListBody(List<int> ids, out int rows)
		{
			const uint rowUnused = 559370416u;
			int n = ids == null ? 0 : ids.Count;
			List<int> valid = new List<int>(n);
			for (int k = 0; k < n; k++)
			{
				// A zero desc is a row the client cannot resolve; drop it.
				if (ids[k] > 0)
				{
					valid.Add(ids[k]);
				}
			}
			ids = valid;
			n = ids.Count;
			TlWriter w = TlWriter.Bare(4 + n * 48);
			w.U32(n);
			for (int i = 0; i < n; i++)
			{
				w.U64((ulong)(i + 1));                  // +0x00  i64 FarmItemID
				w.U32((uint)ids[i]);                    // +0x08  ItemDescNum
				w.U32(0xFFFFFFFFu);                     // +0x0C  cell pos = -1
				w.U32(0xFFFFFFFFu);                     // +0x10  cell size = -1
				w.U32(rowUnused);                       // +0x14
				w.U64(FarmPermanentUnixMs);             // +0x18  i64 expire
				w.U32(0).U32(0).U32(0).U32(0);          // +0x20..+0x2C
			}
			byte[] body = w.Payload();
			rows = n;
			if (n > 0 && FarmDiag())
			{
				TlLog.Info("farm item list rows=" + n + " len=" + body.Length
					+ " hex=" + HexOf(body, 0, Math.Min(body.Length, 4 + 48)));
			}
			return body;
		}

		private static void EnsureFarmState()
		{
			if (_farmStateLoaded)
			{
				return;
			}
			lock (FarmStateLock)
			{
				if (_farmStateLoaded)
				{
					return;
				}
				_farmStateLoaded = true;
				try
				{
					string path = FarmStatePath;
					// v58: 文件不存在也不能 return —— 关掉 ini 之后还要从
					// tbluserfarm 里把农场读回来。
					string[] iniLines = File.Exists(path) ? File.ReadAllLines(path) : new string[0];
					foreach (string line in iniLines)
					{
						string s = line.Trim();
						if (s.Length == 0 || s[0] == '#' || s[0] == ';')
						{
							continue;
						}
						int eq = s.IndexOf('=');
						if (eq <= 0)
						{
							continue;
						}
						int id;
						if (!int.TryParse(s.Substring(0, eq).Trim(), out id))
						{
							continue;
						}
						string[] f = s.Substring(eq + 1).Split('|');
						FarmNames[id] = UnescapeFarmText(f[0]);
						FarmPublicFlags[id] = f.Length < 2 || f[1] != "0";
						FarmTalkingFlags[id] = f.Length >= 3 && f[2] == "1";
						int maxUsers;
						if (f.Length >= 4 && int.TryParse(f[3], out maxUsers))
						{
							FarmMaxUsers[id] = maxUsers;
						}
						ulong created;
						if (f.Length >= 5 && ulong.TryParse(f[4], out created) && created > 0)
						{
							FarmCreated[id] = created;
						}
					}
				}
				catch (Exception ex)
				{
					TlLog.Info("farm state load failed: " + ex.Message);
				}
			}
			// v58 -- ini 读完再去数据库对齐（DB 优先，空库时把 ini 迁移上去）。
			LoadFarmStateFromDb();
		}

		// ==================================================================
		// v58 -- 农场数据入库。用户原话：「农场这种问题，就是缺数据表」。
		//
		// 规则与 v53 的 tbluserquest 完全一致：
		//   · DB 里有行 -> DB 权威，farmstate.ini 只当历史遗留被忽略
		//   · DB 是空的 -> 把 farmstate.ini 里的农场一次性迁移进表
		//   · 之后每次 SaveFarmState 都 upsert 回表
		// 这样删掉 farmstate.ini 也不会丢农场。
		// ==================================================================
		private static void LoadFarmStateFromDb()
		{
			if (Database == null)
			{
				return;
			}
			try
			{
				Database.EnsureFarmSchema();
				// v60 -- 先给 v59 之前就存在的角色补行（老帐号没走过建角色那条路），
				// 再判断「表里有没有行」。否则 4 行 ini 迁移数据会让代码以为
				// 「DB 已经有数据」，把 userNum 1/2 这种老号永久漏在外面。
				try
				{
					int added = Database.BackfillFarms();
					if (added > 0)
					{
						TlLog.Info("tbluserfarm backfilled for " + added + " existing account(s)");
					}
				}
				catch (Exception ex)
				{
					TlLog.Warn("tbluserfarm backfill failed: " + ex.Message);
				}
				long rows = Database.FarmRowCount();
				if (rows > 0)
				{
					Dictionary<int, TlFarmRow> db = Database.LoadFarms();
					lock (FarmStateLock)
					{
						FarmNames.Clear();
						FarmPublicFlags.Clear();
						FarmTalkingFlags.Clear();
						FarmMaxUsers.Clear();
						FarmCreated.Clear();
						foreach (KeyValuePair<int, TlFarmRow> kv in db)
						{
							TlFarmRow r = kv.Value;
							FarmNames[r.FarmUnique] = r.Name ?? "";
							FarmPublicFlags[r.FarmUnique] = r.Public;
							FarmTalkingFlags[r.FarmUnique] = r.Talking;
							FarmMaxUsers[r.FarmUnique] = r.MaxUsers;
							if (r.CreatedUnixMs > 0)
							{
								FarmCreated[r.FarmUnique] = (ulong)r.CreatedUnixMs;
							}
						}
					}
					TlLog.Info("farm state: db rows=" + rows + " (authoritative, ini ignored)");
					return;
				}
				int migrated = 0;
				List<TlFarmRow> snapshot = new List<TlFarmRow>();
				lock (FarmStateLock)
				{
					foreach (int id in FarmNames.Keys)
					{
						snapshot.Add(FarmRowOf(id));
					}
				}
				foreach (TlFarmRow r in snapshot)
				{
					Database.UpsertFarm(r);
					migrated++;
				}
				if (migrated > 0)
				{
					TlLog.Info("farmstate.ini migrated to tbluserfarm: " + migrated + " farm(s)");
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm state db failed: " + ex.Message);
			}
		}

		// Caller must hold FarmStateLock (or accept a torn read).
		private static TlFarmRow FarmRowOf(int id)
		{
			TlFarmRow r = new TlFarmRow();
			r.FarmUnique = id;
			// v60 -- 本服约定 farmUnique == fdUserNum，owner 就是它自己。
			// 不填的话每次 SaveFarmState 都会把 fdOwnerNum 覆盖成 0。
			r.OwnerNum = id;
			string nm;
			FarmNames.TryGetValue(id, out nm);
			r.Name = nm ?? "";
			bool pub;
			r.Public = !FarmPublicFlags.TryGetValue(id, out pub) || pub;
			bool talk;
			r.Talking = FarmTalkingFlags.TryGetValue(id, out talk) && talk;
			int maxUsers;
			r.MaxUsers = FarmMaxUsers.TryGetValue(id, out maxUsers) ? maxUsers : FarmMaxPlayers;
			ulong created;
			r.CreatedUnixMs = FarmCreated.TryGetValue(id, out created) ? (long)created : 0L;
			return r;
		}

		private static void SaveFarmState()
		{
			// v58 -- 除了写 ini，还要 upsert 进 tbluserfarm。
			List<TlFarmRow> snap = new List<TlFarmRow>();
			try
			{
				List<string> lines = new List<string>();
				lines.Add("# TalesLand farm profile state, id=name|public|talking|max|createdUnixMs");
				lock (FarmStateLock)
				{
					List<int> ids = new List<int>(FarmNames.Keys);
					ids.Sort();
					foreach (int id in ids)
					{
						string nm;
						if (!FarmNames.TryGetValue(id, out nm))
						{
							nm = "";
						}
						bool pub;
						if (!FarmPublicFlags.TryGetValue(id, out pub))
						{
							pub = true;
						}
						bool talk;
						if (!FarmTalkingFlags.TryGetValue(id, out talk))
						{
							talk = false;
						}
						int maxUsers;
						if (!FarmMaxUsers.TryGetValue(id, out maxUsers))
						{
							maxUsers = FarmMaxPlayers;
						}
						ulong created;
						if (!FarmCreated.TryGetValue(id, out created))
						{
							created = 0;
						}
						lines.Add(id + "=" + EscapeFarmText(nm) + "|" + (pub ? "1" : "0") + "|" + (talk ? "1" : "0") + "|" + maxUsers + "|" + created);
						snap.Add(FarmRowOf(id));
					}
				}
				File.WriteAllLines(FarmStatePath, lines.ToArray());
			}
			catch (Exception ex)
			{
				TlLog.Info("farm state save failed: " + ex.Message);
			}
			if (Database != null && snap.Count > 0)
			{
				try
				{
					foreach (TlFarmRow r in snap)
					{
						Database.UpsertFarm(r);
					}
				}
				catch (Exception ex)
				{
					TlLog.Warn("farm state db save failed: " + ex.Message);
				}
			}
		}

		private static string EscapeFarmText(string s)
		{
			if (string.IsNullOrEmpty(s))
			{
				return "";
			}
			return s.Replace("%", "%25").Replace("|", "%7C").Replace("\r", "").Replace("\n", " ");
		}

		private static string UnescapeFarmText(string s)
		{
			if (string.IsNullOrEmpty(s))
			{
				return "";
			}
			return s.Replace("%7C", "|").Replace("%25", "%");
		}

		private static string FarmNameOf(int unique, string fallback)
		{
			EnsureFarmState();
			lock (FarmStateLock)
			{
				string nm;
				if (FarmNames.TryGetValue(unique, out nm) && !string.IsNullOrEmpty(nm))
				{
					return nm;
				}
			}
			return fallback;
		}

		private static void SetFarmNameOf(int unique, string name)
		{
			if (unique <= 0 || string.IsNullOrEmpty(name))
			{
				return;
			}
			EnsureFarmState();
			lock (FarmStateLock)
			{
				FarmNames[unique] = name;
			}
			SaveFarmState();
		}

		// ==================================================================
		// v59 -- 创建角色时就落一条农场记录。
		//
		// 用户转述的结论里有一点是对的：「创建角色时漏了插农场记录」。
		// 本服的约定是 farmUnique == fdUserNum（见 ResolveFarmId），农场名
		// 默认等于昵称，期限永久，所以创建角色时把
		// 这一行写进 tbluserfarm 即可，后面进农场只是读。
		//
		// 注意：不要在这里发任何封包。客户端此刻还在角色选择界面，
		// myFarm 要等登录进大厅后由 op23 / op24 去填。
		// ==================================================================
		private static void EnsureFarmRowFor(int userNum, string nickname)
		{
			if (userNum <= 0)
			{
				return;
			}
			EnsureFarmState();
			// v117 -- 账号生成时间（userinfo.fdInsertTime）是农场行的权威锚点：
			//   本服约定 farmUnique == fdUserNum、农场随角色生成，所以行上的
			//   created 必须等于 fdInsertTime，不等 = 数据错位。
			ulong accountCreated = AccountCreatedOf(userNum);
			bool exists;
			lock (FarmStateLock)
			{
				exists = FarmNames.ContainsKey(userNum);
			}
			if (exists)
			{
				// FROZEN v117 -- userNum 复用对账（用户发现"写A读B"）：
				//   TRUNCATE userinfo 会把 auto_increment 归 1，新号复用旧
				//   userNum，而 farmstate.ini / tbluserfarm 里还留着旧账号的
				//   农场行（name/created 都是旧号的）。旧逻辑看到"行已存在"
				//   就 early return，新号静默继承旧数据 —— 表现为【我的农场】
				//   生成日期停在旧号的时间、农场名是旧号昵称。判定：行上
				//   created != 账号 fdInsertTime -> 重绑 name/created 并落库。
				//   （created 一致的行属于本账号，不动 —— 玩家可能已改名农场。）
				ulong bound;
				lock (FarmStateLock)
				{
					FarmCreated.TryGetValue(userNum, out bound);
				}
				if (accountCreated > 0 && bound != accountCreated)
				{
					lock (FarmStateLock)
					{
						FarmNames[userNum] = string.IsNullOrEmpty(nickname) ? ("Farm" + userNum) : nickname;
						FarmCreated[userNum] = accountCreated;
					}
					SaveFarmState();
					TlLog.Info("farm row rebound to account user=" + userNum
						+ " name=" + nickname + " created=" + accountCreated
						+ " (was " + bound + ", userNum reuse)");
				}
				return;
			}
			SetFarmNameOf(userNum, string.IsNullOrEmpty(nickname) ? ("Farm" + userNum) : nickname);
			// v117 -- 直接用 fdInsertTime 盖章，不走 FarmCreatedOf 的字典回退
			//   （防止字典里残留旧账号的 stamp；fdInsertTime 缺失才退回 now）。
			if (accountCreated > 0)
			{
				lock (FarmStateLock)
				{
					FarmCreated[userNum] = accountCreated;
				}
				SaveFarmState();
			}
			else
			{
				FarmCreatedOf(userNum);
			}
			TlLog.Info("farm row created at character creation user=" + userNum
				+ " name=" + nickname + " (tbluserfarm)");
		}

		private static bool FarmPublicOf(int unique)
		{
			EnsureFarmState();
			lock (FarmStateLock)
			{
				bool v;
				if (FarmPublicFlags.TryGetValue(unique, out v))
				{
					return v;
				}
			}
			return true;
		}

		// FROZEN v44 -- 上面那个 return true 就是「农场不再默认上锁」：
		// farmstate.ini 里没有这个农场时默认 public。
		private static void SetFarmPublicOf(int unique, bool isPublic)
		{
			if (unique <= 0)
			{
				return;
			}
			EnsureFarmState();
			lock (FarmStateLock)
			{
				FarmPublicFlags[unique] = isPublic;
			}
			SaveFarmState();
		}

		private static bool FarmTalkingOf(int unique)
		{
			EnsureFarmState();
			lock (FarmStateLock)
			{
				bool v;
				if (FarmTalkingFlags.TryGetValue(unique, out v))
				{
					return v;
				}
			}
			return false;
		}

		private static void SetFarmTalkingOf(int unique, bool talking)
		{
			if (unique <= 0)
			{
				return;
			}
			EnsureFarmState();
			lock (FarmStateLock)
			{
				FarmTalkingFlags[unique] = talking;
			}
			SaveFarmState();
		}

		private static int FarmMaxOf(int unique)
		{
			EnsureFarmState();
			lock (FarmStateLock)
			{
				int v;
				if (FarmMaxUsers.TryGetValue(unique, out v) && v >= 2 && v <= FarmMaxPlayers)
				{
					return v;
				}
			}
			return FarmMaxPlayers;
		}

		private static void SetFarmMaxOf(int unique, int max)
		{
			if (unique <= 0 || max < 2 || max > FarmMaxPlayers)
			{
				return;
			}
			EnsureFarmState();
			lock (FarmStateLock)
			{
				FarmMaxUsers[unique] = max;
			}
			SaveFarmState();
		}

		/// <summary>
		/// Creation timestamp of a farm, unix milliseconds. Stamped on first use
		/// and then read back from farmstate.ini, so the date the farm window
		/// shows stays put instead of moving on every login.
		///
		/// FROZEN v37 -- 农场生成日期的唯一来源。优先 userinfo.fdInsertTime
		/// （账号创建日），没有才用 now。实测 test 号 = 1794727915000
		/// = 2026-11-15 15:31:55，与 fdInsertTime 一致，且已冻结进
		/// farmstate.ini 第 5 段，重登不会再变。
		///
		/// v37: when there is no stamp yet, fall back to the ACCOUNT creation
		/// date (userinfo.fdInsertTime) instead of "now". The farm is granted
		/// with the character, so the account date is the closest thing the
		/// database has to a real farm creation date -- and it means the date
		/// under my-farm stops looking like "today" on the very first login.
		/// There is no per-user farm table anywhere in talesland_db (checked:
		/// only static config tables like tblgamefarminfo / tblfarmitem exist),
		/// so this is the only historical anchor available.
		/// </summary>
		private static ulong FarmCreatedOf(int unique)
		{
			if (unique <= 0)
			{
				return 0;
			}
			EnsureFarmState();
			lock (FarmStateLock)
			{
				ulong v;
				if (FarmCreated.TryGetValue(unique, out v) && v > 0)
				{
					return v;
				}
			}
			ulong now = AccountCreatedOf(unique);
			if (now == 0)
			{
				now = (ulong)(DateTime.UtcNow - UnixEpoch).TotalMilliseconds;
			}			lock (FarmStateLock)
			{
				FarmCreated[unique] = now;
			}
			SaveFarmState();
			TlLog.Info("farm created stamp for " + unique + " = " + now);
			return now;
		}

		private static readonly Dictionary<int, ulong> AccountCreated = new Dictionary<int, ulong>();

		/// <summary>
		/// userinfo.fdInsertTime as unix milliseconds, cached. 0 when unknown.
		/// The column holds server-local wall clock time, hence the
		/// DateTimeKind.Local round trip.
		/// </summary>
		private static ulong AccountCreatedOf(int userNum)
		{
			if (userNum <= 0)
			{
				return 0;
			}
			lock (FarmStateLock)
			{
				ulong cached;
				if (AccountCreated.TryGetValue(userNum, out cached))
				{
					return cached;
				}
			}
			ulong found = 0;
			try
			{
				using (MySqlConnection c = new MySqlConnection(AgentServer.Conf.Connstr))
				{
					c.Open();
					using (MySqlCommand cmd = new MySqlCommand("SELECT fdInsertTime FROM userinfo WHERE fdUserNum=@n", c))
					{
						cmd.Parameters.AddWithValue("@n", userNum);
						object o = cmd.ExecuteScalar();
						if (o != null && o != DBNull.Value)
						{
							DateTime dt = Convert.ToDateTime(o);
							if (dt.Year >= 2000 && dt.Year <= 2100)
							{
								found = (ulong)new DateTimeOffset(
									DateTime.SpecifyKind(dt, DateTimeKind.Local)).ToUnixTimeMilliseconds();
							}
						}
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("account created date " + userNum + ": " + ex.Message);
			}
			lock (FarmStateLock)
			{
				AccountCreated[userNum] = found;
			}
			return found;
		}

		private static byte[] FarmInfo(int unique, string name)
		{
			return FarmInfo(unique, name, false);
		}

		private static byte[] FarmInfo(int unique, string name, bool silent)
		{
			// ==============================================================
			// v57 -- 信封从 sub 18 换成 sub 24（FARM_GET_MY_FARM_INFO_OK）。
			//
			// 旧注释说「sub 24 走的是完全不同的 handler，所以 myFarm 填不进去」
			// —— 这条结论是错的。实测两个解析点：
			//
			//   idx 6 = 0x950A71  sub 18 FARM_CREATE_FARM_FAILED
			//     U32 result
			//     Farm struct -> 先解析到临时对象，再 0x59A510 拷贝进 myFarm
			//     U8 flag     -> flag==0 触发 vtable+0x5F8
			//                    = 「ファームを作成するのに成功しました。」弹窗
			//
			//   idx 9 = 0x95109E  sub 24 FARM_GET_MY_FARM_INFO_OK      ★
			//     U32 result  (0=成功；非 0 会再读一个 U32 走 +0x670 失败分支)
			//     Farm struct -> 0x919970 **直接写进 myFarm(singleton+0xA8D8)**
			//     call vtable+0x66C(edi=&myFarm)   <- 把 myFarm 交给农场管理器
			//                                         刷新已打开窗口的副本
			//     没有尾部 flag 字节
			//
			// 关键差别就在最后那一行：sub 24 会把 &myFarm 推给 vtable+0x66C，
			// 农场窗口因此能刷新自己那份副本（窗口创建时 0x80508C 拷的
			// [esi+0x40]）。sub 18 推的是 +0x5F8，那是「农场变了」的提示，
			// 不刷新副本。副本里 farmUnique 一直是 0 -> 点「Myファームに入る」
			// 走 0x805AFF 无农场分支 -> 0x805B47 -> 0x804B10 ->
			// 去开 gui\Farm\FarmTicketBuy.gui -> 这个 gui 在任何 pkg 里都没有
			// -> 「ユーザーインターフェイスを作成することができません。
			//     gui\Farm\FarmTicketBuy.gui: Cannot open file!」
			//
			// 所以信封固定用 sub 24（FARM_GET_MY_FARM_INFO_OK），不再提供退回
			// sub 18 的开关 —— sub 18 推的是 +0x5F8「农场变了」提示，不刷新
			// 客户端那份 myFarm 副本，用了就回到「点不进去农场」的老毛病。
			// ==============================================================
			TlWriter body = TlWriter.Bare(80);
			body.U32(0);
			WriteFarm(body, unique, name);
			byte[] payload = body.Payload();
			return FarmWrap((int)TlFarmPacket.FARM_GET_MY_FARM_INFO_OK, payload);
		}

		/// <summary>
		/// v63 -- 主动把 myFarm 推给客户端（sub 24，silent=true）。
		///
		/// 客户端只在「农场窗口构造函数」里拷一次 myFarm（见 CHANNEL_LIST_REQ
		/// 处的反汇编注释）。拷贝那一刻 myFarm 是空的，整个窗口就永久停在
		/// 「无农场 / 無料体験」状态，按鈕直接去开 FarmTicketBuy.gui。
		/// 所以凡是「玩家可能马上要开农场窗口」的时刻都要推一次。
		/// </summary>
		private static void PushMyFarm(NetworkStream stream, TlLink link, Session session, TlDb db)
		{
			if (stream == null || link == null || session == null)
			{
				return;
			}
			int selfFarm = ResolveFarmId(0, session);
			if (selfFarm <= 0)
			{
				return;
			}
			string nick = db != null ? NicknameOf(db, session.AccountId ?? 0) : "";
			try
			{
				Send(stream, link, FarmInfo(selfFarm, FarmNameOf(selfFarm, nick), true));
			}
			catch (Exception ex)
			{
				TlLog.Warn("push my farm failed: " + ex.Message);
			}
		}

		// Several farm commands carry a farmUnique field in which the client
		// writes 0 to mean "my own farm". Feeding that 0 into the Farm struct
		// makes farmUniqueNum zero, which blanks the farm name and makes the
		// HUD capacity read "1/0" -- the right-hand number is a lookup on the
		// farm id (0x7F61F8 -> [esi+0x38] -> ... -> 0x75F930 over the global
		// farm-room table), and farm 0 is not in it. Always resolve to a real id.
		private static int ResolveFarmId(int sent, Session session)
		{
			if (sent > 0)
			{
				return sent;
			}
			return session != null ? (session.AccountId ?? 0) : 0;
		}

		// ---- friends ----------------------------------------------------
		// friendstate.ini keeps both halves of the relation:
		//     A:<usernum>=<nick>,<nick>   accepted friends
		//     P:<usernum>=<nick>,<nick>   inbound requests waiting for me
		// A bare "<usernum>=..." line is still read as the accepted list so
		// files written by the previous build keep working.
		private static readonly object FriendLock = new object();
		private static Dictionary<int, List<string>> FriendList;
		private static Dictionary<int, List<string>> PendingList;
		private static Dictionary<int, List<string>> BlockedList;

		private static void EnsureFriendState()
		{
			if (FriendList != null)
			{
				return;
			}
			lock (FriendLock)
			{
				if (FriendList != null)
				{
					return;
				}
				Dictionary<int, List<string>> accepted = new Dictionary<int, List<string>>();
				Dictionary<int, List<string>> pending = new Dictionary<int, List<string>>();
				Dictionary<int, List<string>> blocked = new Dictionary<int, List<string>>();
				try
				{
					if (File.Exists("friendstate.ini"))
					{
						foreach (string raw in File.ReadAllLines("friendstate.ini"))
						{
							string line = raw.Trim();
							if (line.Length == 0 || line[0] == '#')
							{
								continue;
							}
							int eq = line.IndexOf('=');
							if (eq <= 0)
							{
								continue;
							}
							string keyText = line.Substring(0, eq).Trim();
							bool isPending = keyText.StartsWith("P:", StringComparison.Ordinal);
							bool isBlocked = keyText.StartsWith("B:", StringComparison.Ordinal);
							if (isPending)
							{
								keyText = keyText.Substring(2);
							}
							else if (isBlocked)
							{
								keyText = keyText.Substring(2);
							}
							else if (keyText.StartsWith("A:", StringComparison.Ordinal))
							{
								keyText = keyText.Substring(2);
							}
							int key;
							if (!int.TryParse(keyText, out key))
							{
								continue;
							}
							List<string> names = new List<string>();
							foreach (string part in line.Substring(eq + 1).Split(','))
							{
								string nick = part.Trim();
								if (nick.Length > 0 && !names.Contains(nick))
								{
									names.Add(nick);
								}
							}
							Dictionary<int, List<string>> target = isPending ? pending
								: (isBlocked ? blocked : accepted);
							target[key] = names;
						}
					}
				}
				catch (Exception)
				{
				}
				FriendList = accepted;
				PendingList = pending;
				BlockedList = blocked;
			}
		}

		private static void SaveFriendState()
		{
			try
			{
				List<string> lines = new List<string>();
				lines.Add("# TalesLand friends. A:<usernum>=accepted  P:<usernum>=waiting  B:<usernum>=blocked");
				lock (FriendLock)
				{
					foreach (KeyValuePair<int, List<string>> kv in FriendList)
					{
						if (kv.Value.Count > 0)
						{
							lines.Add("A:" + kv.Key + "=" + string.Join(",", kv.Value.ToArray()));
						}
					}
					foreach (KeyValuePair<int, List<string>> kv in PendingList)
					{
						if (kv.Value.Count > 0)
						{
							lines.Add("P:" + kv.Key + "=" + string.Join(",", kv.Value.ToArray()));
						}
					}
					foreach (KeyValuePair<int, List<string>> kv in BlockedList)
					{
						if (kv.Value.Count > 0)
						{
							lines.Add("B:" + kv.Key + "=" + string.Join(",", kv.Value.ToArray()));
						}
					}
				}
				File.WriteAllLines("friendstate.ini", lines.ToArray());
			}
			catch (Exception ex)
			{
				TlLog.Warn("friend save failed " + ex.Message);
			}
		}

		private static List<string> ListOf(Dictionary<int, List<string>> map, int userNum)
		{
			EnsureFriendState();
			lock (FriendLock)
			{
				List<string> names;
				if (map.TryGetValue(userNum, out names))
				{
					return new List<string>(names);
				}
			}
			return new List<string>();
		}

		private static void AddTo(Dictionary<int, List<string>> map, int userNum, string nickname)
		{
			EnsureFriendState();
			lock (FriendLock)
			{
				List<string> names;
				if (!map.TryGetValue(userNum, out names))
				{
					names = new List<string>();
					map[userNum] = names;
				}
				if (!names.Contains(nickname))
				{
					names.Add(nickname);
				}
			}
			SaveFriendState();
		}

		private static void RemoveFrom(Dictionary<int, List<string>> map, int userNum, string nickname)
		{
			EnsureFriendState();
			lock (FriendLock)
			{
				List<string> names;
				if (map.TryGetValue(userNum, out names))
				{
					names.Remove(nickname);
				}
			}
			SaveFriendState();
		}

		private static List<string> FriendsOf(int userNum)
		{
			EnsureFriendState();
			return ListOf(FriendList, userNum);
		}

		private static List<string> BlockedOf(int userNum)
		{
			EnsureFriendState();
			return ListOf(BlockedList, userNum);
		}

		private static void AddBlockOf(int userNum, string nickname)
		{
			EnsureFriendState();
			AddTo(BlockedList, userNum, nickname);
		}

		private static void RemoveBlockOf(int userNum, string nickname)
		{
			EnsureFriendState();
			RemoveFrom(BlockedList, userNum, nickname);
		}

		/// <summary>
		/// FROZEN v110 — 在线判断依据：Online 字典（userNum -> 昵称）。
		/// 登录/进入世界时 MarkOnline 写入，socket 断开且无同账号连接时移除，
		/// 所以这里的结果就是真实的绿/灰。status=1 给在线（绿），0 给离线（灰）。
		/// </summary>
		private static int StatusOfNick(string nick)
		{
			if (string.IsNullOrEmpty(nick))
			{
				return 0;
			}
			lock (SendLock)
			{
				foreach (string value in Online.Values)
				{
					if (value == nick)
					{
						return 1;
					}
				}
			}
			return 0;
		}

		/// <summary>
		/// 反查「谁把我加为好友」并把我的最新状态推给他们。
		///
		/// FROZEN v112 -- 必须用 sub 4，不能用 sub 6！
		///   sub 6 处理器（0x949D95）对缓存 vector 0xA32C 无条件 push_back
		///   （0x949EA4-0x949EB9：查找循环比较结果被丢弃，esi==size 使 jb 永不
		///   成立），收多少条就存多少条 —— 每次上下线推一条 sub6 就会在好友
		///   列表叠出一行同名好友（12:40 截图的 8 个 00000 就是这么来的）。
		///   sub 4 处理器（0x949B85）按 nick 查缓存，命中只更新 rec+0xC8 并
		///   调树控件 vtbl+0x9E0(nick,status) 即时刷新节点，未命中才插入 ——
		///   这才是原版的状态更新通道。
		/// </summary>
		private static void BroadcastPresence(int userNum, string nick, bool online)
		{
			if (userNum <= 0 || string.IsNullOrEmpty(nick))
			{
				return;
			}
			EnsureFriendState();
			List<int> watchers = new List<int>();
			lock (FriendLock)
			{
				foreach (KeyValuePair<int, List<string>> kv in FriendList)
				{
					if (kv.Key != userNum && kv.Value.Contains(nick))
					{
						watchers.Add(kv.Key);
					}
				}
			}
			foreach (int watcher in watchers)
			{
				PushToUser(watcher, Community(4,
					TlWriter.Bare(48).Ansi(nick).U8(online ? 1 : 0).Payload(), false));
			}
			if (watchers.Count > 0)
			{
				TlLog.Info("presence " + nick + " " + (online ? "online" : "offline")
					+ " -> " + watchers.Count + " friends (sub4)");
			}
		}

		private static List<string> PendingOf(int userNum)
		{
			// v142 -- 恢复真实队列（配合 sub2 写入 / sub8 sub11 sub26 移除）。
			// 登录时 SendFriendLists 会读这里，把待确认申请以 sub6(status=4)
			// 记录行下发；这就是 B 重新登录后仍能看到申请的唯一通道
			// （客户端从不发 sub29，且 sub30 在分发表里是 IGNORE）。
			return ListOf(PendingList, userNum);
		}

		private static void AddFriendOf(int userNum, string nickname)
		{
			EnsureFriendState();
			AddTo(FriendList, userNum, nickname);
		}

		private static void RemoveFriendOf(int userNum, string nickname)
		{
			EnsureFriendState();
			RemoveFrom(FriendList, userNum, nickname);
		}

		private static void AddPendingOf(int userNum, string nickname, string message)
		{
			// v142 -- 真正入队。sub2 只写 B 的 pending，不建好友关系；
			// 等 B 点【受諾】(sub8) 才 AddFriendOf 双向。
			if (userNum <= 0 || string.IsNullOrEmpty(nickname))
			{
				return;
			}
			EnsureFriendState();
			AddTo(PendingList, userNum, nickname);
			SaveFriendState();
			TlLog.Info("community pending add user=" + userNum + " nick='" + nickname + "'"
				+ (string.IsNullOrEmpty(message) ? "" : " msg='" + message + "'"));
		}

		private static void RemovePendingOf(int userNum, string nickname)
		{
			EnsureFriendState();
			RemoveFrom(PendingList, userNum, nickname);
		}

		/// <summary>
		/// One row of GET_FRIEND_LIST_ACCEPTED_ACK, field for field from
		/// GetAcceptedFriendList_7406: i16+Big5 nickname, i16 0, i32 farmUnique,
		/// i64 expire, u8 notBlocked, i16 group, i64 lastLogout, u32+Big5 memo,
		/// i16 friendType, i16 0, u8 blocked, u8 0, i64 0.
		/// </summary>
		private static List<byte[]> FriendRows(TlDb db, int me)
		{
			List<byte[]> rows = new List<byte[]>();
			if (me <= 0)
			{
				return rows;
			}
			foreach (string nick in FriendsOf(me))
			{
				TlCharacter other = db != null ? db.FindByNickname(nick) : null;
				int farmUnique = other != null ? other.Id : 0;
				TlWriter row = TlWriter.Bare(96);
				row.Ansi(nick);
				row.U16(0);
				row.U32(farmUnique);
				row.U64(FarmPeriodEnd);
				row.Bool(true);      // notBlocked
				row.U16(0);          // group
				row.U64(0);          // lastLogout
				row.Ansi("");        // memo
				row.U16(0);          // friendType
				row.U16(0);
				row.Bool(false);     // blocked
				row.U8(0);
				row.U64(0);
				rows.Add(row.Payload());
			}
			return rows;
		}

		/// <summary>
		/// Community strings are length-prefixed, but the prefix width differs
		/// between the request and response directions in the original server
		/// (requests read i16 + Big5, responses write i32 + ANSI). Accept both so
		/// a nickname never comes back as mojibake.
		/// </summary>
		private static string ReadCommunityName(TlReader reader)
		{
			int save = reader.Position;
			try
			{
				int n = reader.U16();
				if (n > 0 && n <= 40 && n <= reader.Remaining)
				{
					byte[] raw = reader.Bytes(n);
					string s = Big5.GetString(raw).Trim();
					if (s.Length > 0 && IsPrintableName(s))
					{
						return s;
					}
				}
			}
			catch (EndOfStreamException)
			{
			}
			reader.Position = save;
			try
			{
				return reader.String();
			}
			catch (EndOfStreamException)
			{
				return "";
			}
		}

		private static bool IsPrintableName(string s)
		{
			foreach (char c in s)
			{
				if (c < 0x20)
				{
					return false;
				}
			}
			return true;
		}

		private static readonly System.Text.Encoding Big5 =
			System.Text.Encoding.GetEncoding(950);

		private static void WriteFarm(TlWriter w, int unique, string name)
		{
			// Field order verified against the client's own deserializer at
			// 0x919970: U32,U32,U32,U32,String,String,U64,U64,U8,U8,U32,U32.
			// The matching copy constructor 0x59A510 copies the same offsets, so
			// the struct is 0x64 bytes:
			//   +0x00 = farmUniqueNum   (0x95D75B compares it with the packet)
			//   +0x10 = farm name       (std::string, read by 0x919560)
			//   +0x2C = notice / memo
			//   +0x48 = rental period start (FILETIME)
			//   +0x50 = rental period end   (FILETIME) <- 0x804302 formats THIS one
			//   +0x58 = public flag     (0x95D81F compares it with the new mode)
			// The public flag MUST carry the real value: sending false makes every
			// farm render with the padlock, which is why locked-looking farms could
			// still be entered (53 said public, the struct said locked).
			//
			// The two U64s used to be 0. A zero expiry makes the client treat the
			// farm as a lapsed rental: the park-clown dialog shows MSG_NO_KEEP_FARM
			// and swaps its join button for the "buy farm point" branch, which
			// loads gui\farm\FarmTicketBuy.gui -- absent from every package of this
			// build. Always send a live period.
			//
			// ------------------------------------------------------------------
			// 租期。两个 u64 各司其职（FROZEN v116，2026-12-05 反汇编实证，
			// 推翻 v55 的「两个槽一律填期限」）：
			//
			//   +0x48（periodA）-- 全 exe 唯一消费者是 MyFarmJoin 的过期比较
			//     0x8059E4：mov ecx,[esi+0xa920] / mov eax,[esi+0xa924]
			//     （农场结构基址 = esi+0xA8D8，0x805A86 的 [esi+0xA8D8] =
			//     farmUniqueNum 证实），64 位减 now，>0 正常 / <0 弹
			//     FarmTicketBuy.gui。前置闸门 0x8059CA `test ebx,ebx / je`
			//     （ebx=atoi(CheckFarmPeirod)，ServerSettings 修复后客户端
			//     吃到 0 直接跳过整段比较）。此槽从不被显示。
			//     -> 必须是未来值，保持 2099 期限。
			//
			//   +0x50（periodB）-- 农场窗口/资料卡把它当【生成日期】打印
			//     （0x804302 格式化，单位 unix ms：现网 periodB=2099 unix ms
			//     实测显示「2099年12月31日」）。用户双截图比对证实：
			//     该槽正确值 = 角色生成时间（农场随角色生成）。
			//     全 exe 扫描 +0x50 无任何过期比较引用 -> 填过去时间无风险。
			//     -> 填 FarmCreatedOf(unique)（fdInsertTime 优先，永不回 0）。
			//
			//   v55 的「第一个 2099 + 第二个生成日仍被判过期」前提是当时
			//   CheckFarmPeirod 没吃到 0（最终根因见 FROZEN v119：op23 包
			//   从 v37 起被错加 U32 TYPE 导致整包错位），比较被强制执行；
			//   v119 修好包格式后闸门生效，且 periodA 恒为未来值后
			//   无论闸门状态如何比较都通过。
			// ------------------------------------------------------------------
			ulong periodA = FarmDeadlineUnixMs();
			ulong periodB = FarmCreatedOf(unique);
			string farmName = FarmNameOf(unique, name);
			if (string.IsNullOrEmpty(farmName))
			{
				// An EMPTY farm name is not cosmetic: client 0x8059D4 tests
				// [manager+0xA8E8] (farm struct +0x10) before it ever looks at the
				// deadline, and jumps straight to the "period expired" branch when
				// it is empty. That is the buy-a-farm-ticket popup that appeared
				// after creating a chat farm (the 725 echo blanked the name), and
				// it stayed until the name came back. Never send an empty name.
				farmName = unique > 0 ? ("Farm" + unique) : "Farm";
				TlLog.Warn("farm name missing for " + unique + " -> '" + farmName + "'");
			}
			bool isPublic = FarmPublicOf(unique);
			TlLog.Info("farm period farm=" + unique
				+ " a(deadline)=" + periodA + " b(created)=" + periodB
				+ " days=" + FarmDays());
			// Ansi (Big5) instead of String (Latin1): the farm name is the same
			// kind of text as a nickname, and a CJK farm name used to arrive as
			// question marks. Both writers emit the same u32 length prefix, so
			// pure-ASCII names are byte-identical.
			// v40: the last two U32s used to be 0/0. They are the farm struct's
			// +0x5C and +0x60 (0x919A0B / 0x919A18), i.e. capacity and the live
			// occupant count -- the two numbers the in-farm header prints as
			// "人数 X/Y". Sending 0 made the header read "1/0". The bool at
			// +0x59 right after the public flag is the talking state, the same
			// switch 725 reports, so the header can tell an open chat farm from
			// a closed one without waiting for the next list poll.
			int farmCap = FarmMaxOf(unique);
			int farmUsers = RoomUsers(900000 + GameKindFarm + unique).Count;
			w.U32(unique).U32(0).U32(0).U32(FarmMapType)
			 .Ansi(farmName).Ansi("")
			 .U64(periodA).U64(periodB)
			 .Bool(isPublic).Bool(FarmTalkingOf(unique))
			 .U32((uint)farmCap).U32((uint)Math.Max(0, farmUsers));
		}

		// 334 sub = 16, the chat-farm / my-farm list, parsed at 0x94FDED.
		//
		// Header:
		//   0x94FE01 u32 -> mode      (0..3, jump table 0x9530CC)
		//   0x94FE10 u32 -> A
		//   0x94FE1F u32 -> B
		// mode 0 (0x94FE49) continues with:
		//   0x94FE5F u32 -> count
		//   0x94FE6E u32 -> C
		// then `count` rows of 0x90 bytes, read in exactly this wire order:
		//   0x94FEBF u32   +0x20
		//   0x94FED1 u32   +0x24
		//   0x94FEDE STR   +0x00
		//   0x94FEF2 u8    +0x28
		//   0x94FF04 u8    +0x29
		//   0x94FF11 BOOL  +0x2A
		//   0x94FF20 BOOL  +0x2B
		//   0x94FF2F BOOL  +0x2C
		//   0x94FF3E BOOL  +0x2D
		//   0x94FF52 u8    +0x2E
		//   0x94FF64 u8    +0x2F
		//   0x94FF76 u8    +0x30
		//   0x94FF88 u32   +0x34
		//   0x94FF9A u32   +0x38
		//   0x94FFA7 STR   +0x64
		//   0x94FFB4 0x9314C0 sub-block -> +0x40, itself u8 / u8 / u8 / STR
		//   0x94FFC5 u32   nested count
		//   nested x (u8, BOOL, STR)
		//   0x950040 BOOL  +0x3C
		// friendopt.ini: farmdiag=1 -> dump the exact bytes of the two farm
		// blocks the client actually renders from (op 16 list row and the
		// 0x64 farm struct inside the 111 card). Off by default: the list row
		// is polled every two seconds, so the row hex is only logged when it
		// CHANGES.
		private static int _farmDiag = -1;
		private static string _lastListRowHex;

		private static bool FarmDiag()
		{
			if (_farmDiag < 0)
			{
				_farmDiag = FriendOpt("farmdiag", "0").Trim() == "1" ? 1 : 0;
			}
			return _farmDiag == 1;
		}

		// ------------------------------------------------------------------
		// op 16 header mode. The client validates it at 0x94FE32:
		//   cmp eax,3 / ja 0x95094D          ; >3 -> bail
		//   jmp dword ptr [eax*4 + 0x9530CC] ; 0->0x94FE49 1->0x9501E8
		//                                    ; 2->0x950451 3->0x9506C1
		// The four cases are four DIFFERENT lists, and the only structural
		// difference is how many header u32s they read before the row loop:
		//   mode 0 : 3 common + 2  = 5 words  (mode, A, B, COUNT, C)
		//   mode 1 : 3 common + 1  = 4 words  (mode, A, B, COUNT)
		//   mode 2 : 3 common + 1  = 4 words  (mode, A, B, COUNT)
		//   mode 3 : (not traced yet, same 4-word shape)
		// The row body is byte-identical in every mode (0x94FEB0 vs 0x950240
		// vs 0x9504B0 all read u32,u32,str,u8,u8,BOOL*4,u8*3,u32,u32,str,
		// 0x9314C0 block,u32 nested,*(u8,BOOL,str),BOOL).
		//
		// v38: we used to send mode 0 with five words. Mode 0 is NOT the chat
		// farm list -- the farm window has four separate lists (my farm,
		// talking/chat farms, popular/piero farms, weekly farms) and the
		// talking-farm request is op 12 (the one polled every two seconds).
		// Answering it with mode 0 put our row into the wrong list: the chat
		// panel stayed empty, and the my-farm panel got a row it never asked
		// for (name blank, capacity 1/0). The chat list is mode 1.
		//
		// friendopt.ini:  farmlistmode=1 (default, chat farm list)
		//                 farmlistmode=0 (old five-word my-farm form)
		//                 2 / 3        (popular / weekly, untested)
		// Read live, so it can be flipped without a restart.
		// ------------------------------------------------------------------
		// v39: the mode is the tab the CLIENT asked for.
		//
		// ★ FROZEN -- farmlistmode 键已固化（2026-12-05 02:00）
		//   原来这里读 FriendOpt("farmlistmode","-1"): -1 = 回显 tab，0..3 = 强制。
		//   实测只有「回显 tab」是对的，其余三个值是实验残留，误配一次
		//   整个农场列表就空掉（mode 与 tab 不符时客户端不画任何行）。
		//   现在无条件回显 tab，friendopt.ini 里写 farmlistmode 已无效。
		private static int FarmListMode(int tab)
		{
			return (tab < 0 || tab > 3) ? 1 : tab;
		}

		// A / B are the two words mode 1 hands to the window at vtable+0x3B0
		// (mode 0 handed them at +0x34/+0x40 instead). A = total rows, B = page.
		//
		// ★ FROZEN -- farmlistab 键已固化（2026-12-05 02:00）
		//   原来这里解析 "a,b" 两段覆盖 A/B，纯属探测「客户端到底读哪一格」的
		//   临时手段。现已确认 A=count / B=0 即正确，解析块整段删除。
		//   friendopt.ini 里写 farmlistab 已无效。
		private static void FarmListHeader(TlWriter w, int mode, int count)
		{
			w.U32((uint)mode);
			int a = count;
			int b = 0;
			w.U32((uint)Math.Max(0, a));
			w.U32((uint)Math.Max(0, b));
			w.U32((uint)count);
			if (mode == 0)
			{
				// mode 0 reads one extra word before the loop.
				w.U32(0);
			}
		}

		// The 0x90-byte row. The WIRE order was read straight out of the client
		// reader (mode 1, 0x950240..0x9503F8). The STORED offsets differ for
		// three of the fields, because the parser widens/relocates them:
		//
		//   wire #3  string  -> row+0x00  (parsed, never rendered)
		//   wire #16 block   -> row+0x40 = { u32(from 1 byte) type, u8, u8, str }
		//                      the block's string lands at row+0x48
		//
		// 0x7F9EE0 (row -> UI piece, called from 0x807440 for the 10 visible
		// slots) reads exactly these three:
		//
		//   row+0x48 -> the farm NAME control   (only set when non-empty:
		//               0x7F9F5D calls string::empty and skips on true)
		//   row+0x24 -> "map_farm\mapImage\farmMapImage_small%d.png"
		//   row+0x40 -> CTRFarmTalkRoomPiece::setFarmRoomPiece type index,
		//               1-based (0x7F9FC5 mov edi,[ebx+0x40] / dec edi) and
		//               bounds-checked against typeCount; out of range logs
		//               "%s - cannot set talk type" and drops the piece.
		//
		// v38 and earlier put the name in wire slot #3 and left the block at
		// type 0 with an empty string, i.e. an invalid talk type and a blank
		// name control. That is the whole "建了聊天农场但列表是空白、名字空、0/0".
		// v144 -- 一行聊天农场记录的字段段（不含表头）。表头由调用方写，
		// 这样 op16 轮询可以一次下发多行。name/owner 按 farmUnique 查
		// （本服 farmUnique == fdUserNum），不能再用轮询者自己的账号 ——
		// 那正是「别人的聊天农场行显示成我的名字/进不去」的另一半原因。
		private static void FarmListRowFields(TlWriter w, int farmUnique, TlDb db)
		{
			string farmName = FarmNameOf(farmUnique, NicknameOf(db, farmUnique));
			if (string.IsNullOrEmpty(farmName))
			{
				farmName = farmUnique > 0 ? ("Farm" + farmUnique) : "Farm";
			}
			string owner = NicknameOf(db, farmUnique);
			int max = FarmMaxOf(farmUnique);
			int occupants = RoomUsers(900000 + GameKindFarm + farmUnique).Count;
			// ★ FROZEN -- farmtalktype / farmmaptype 两键已固化（2026-12-05 02:00）
			//   talkType 恒 1（聊天农场类型），mapType 恒 0（farmMapImage_small%d）。
			//   原来这两个值读 friendopt.ini，但客户端渲染只认这一组常量：
			//   talkType<1 会被判成非法类型 -> 名字控件空白 + "[0/0]"，
			//   mapType 非 0 会去加载不存在的 farmMapImage_small%d.png。
			//   friendopt.ini 里写 farmtalktype / farmmaptype 已无效。
			const int talkType = 1;
			const int mapType = 0;
			w.U32((uint)farmUnique);                    // +0x20
			w.U32((uint)Math.Max(0, mapType));          // +0x24 farmMapImage_small%d
			w.Ansi(farmName);                           // +0x00  (parsed, not rendered)
			w.U8(FarmPublicOf(farmUnique) ? 1 : 0);     // +0x28
			w.U8(FarmTalkingOf(farmUnique) ? 1 : 0);    // +0x29
			w.U8(1).U8(1).U8(1).U8(1);                  // +0x2A..+0x2D talk-type flags
			w.U8(0).U8(0).U8(0);                        // +0x2E..+0x30
			w.U32((uint)max);                           // +0x34 capacity
			w.U32((uint)Math.Max(0, occupants));        // +0x38 occupants
			w.Ansi(owner);                              // +0x64 owner
			// v41: the 0x9314C0 block at row+0x40 is NOT { type, public, talking }.
			// 0x931A40 (its writer) dumps farmInfo+0x00 / +0x04 / +0x05, and the
			// 724 request proves what those three bytes are:
			//   04-00-00-00 | 01 | 01 14 00 | "0000test2"
			//                       ^type ^max ^?
			// i.e. +0x04 is the USER COUNT LIMIT the player picked in
			// Farm_MakeRoom (Sel_UserNumList, 0x14 = 20), not a public flag.
			// Confirmation from the renderer: CTRFarmTalkRoomPiece::setFarmRoomPiece
			// prints "[%d/%d]" (0xb46368) with
			//   0x7FA0C1 mov eax,[ebx+0x84] / sub from [ebx+0x88] / /0x48   -> row's
			//          nested user vector size = 人数
			//   0x7FA0E4 movzx ecx, byte ptr [ebx+0x44]                     -> 上限
			// so row+0x44 IS the printed limit. It used to carry the public flag (1),
			// which is why every chat farm row read "[1/1]" instead of "[1/20]".
			// FROZEN v42 -- 第 2 个字节必须是人数上限（max），不是 public。
			// 客户端 0x8EF421 用 byte[cache+0x184] 当顶栏上限，写 public 就是 1/1。
			w.U8(talkType).U8(max).U8(FarmTalkingOf(farmUnique) ? 1 : 0);
			w.Ansi(farmName);                           //   -> row+0x48, the rendered name
			w.U32(0);                                   // nested count
			w.U8(0);                                    // +0x3C
		}

		// v144 -- 单行兼容包装（表头 count=1 + 一行）。op16 轮询走多行路径，
		// 这里保留是因为文件头注释与既有取证都以 FarmListRow 为锚点。
		private static byte[] FarmListRow(int farmUnique, TlDb db, Session session, int tab)
		{
			TlWriter w = TlWriter.Bare(256);
			FarmListHeader(w, FarmListMode(tab), 1);
			FarmListRowFields(w, farmUnique, db);
			return w.Payload();
		}

		// Empty form of the same reply: same mode, zero rows. Only the header
		// is consumed because the loop count is 0 (0x950236 `jbe`).
		private static byte[] FarmListEmpty(int tab)
		{
			TlWriter w = TlWriter.Bare(24);
			FarmListHeader(w, FarmListMode(tab), 0);
			return w.Payload();
		}

		// FARM_CHANGE_TALKING_MODE (725) body, proven from the client parser
		// at 0x95D8B3:
		//
		//   0x95D8C2 read u32      -> result      (0 = ok, anything else bails)
		//   0x95D8E3 read BOOL(1B) -> talking     (0x919540, cmp al,1 / sete)
		//   0x95D901 call 0x9314C0 -> farmInfo at [ebp-0x5EC]
		//
		// and 0x9314C0 (this = &farmInfo, arg = reader) is exactly:
		//
		//   read 1 byte -> movzx -> [farmInfo+0x00] as a DWORD  (talk type)
		//   read 1 byte -> [farmInfo+0x04]                      (MAX USERS)
		//   read 1 byte -> [farmInfo+0x05]                      (unused by the HUD)
		//   read str    -> [farmInfo+0x08]                      (name)
		//
		// 0x95D90D then compares farmInfo+0x08 with the cached name at
		// [client+0xA8E4] and copies it over when different, which is the
		// string the farm HUD prints. We used to send only
		// `u32 + u8 + string`, so the client ate the string's length dword as
		// the three type bytes and then read a bogus name -> HUD went blank
		// right after creating a chat farm.
		//
		// v42: byte +0x04 is the user limit, NOT the public flag. Proof chain:
		//   0x59EF40 (725 callback) -> 0x5B4C50(this+0x14, talking, &farmInfo)
		//     0x5B4C50: [obj+0x171]=talking  [obj+0x180]=farmInfo[0] (dword)
		//               [obj+0x184]=farmInfo[4]  [obj+0x185]=farmInfo[5]
		//   0x59EF40 -> call [singleton(0x9012F0 = 0xC9ED00).vtable+0x15C]
		//     vtable 0xB55A08 +0x15C = 0x8F7CB0 = "add ecx,0xC0C / jmp 0x8EF380"
		//   0x8EF380:
		//     0x8EF40D mov cl,[cache+0x171]        ; talking
		//     0x8EF415 je 0x8EF42A                 ; off -> default branch
		//     0x8EF417 mov ecx,[cache+0x180]       ; talk type, must be non-zero
		//     0x8EF421 movzx ecx, byte[cache+0x184]; <== MAX USERS when on
		//     0x8EF42A movzx ecx, byte[farmMgr+0xA428] / sub ecx,2   ; 20-2=18
		//     0x8EF444 (vec[+0x78]-vec[+0x74])/4   ; current users
		//     0x8EF452 push 0xB54E64 = "<color=fefb1d>%d</color>/%d"
		//     0x8EF46B call [edx+0xc]              ; set the HUD text
		// So when the talking farm is on the HUD max is EXACTLY farmInfo+0x04.
		// We used to put the public flag there, which is 1 -> the HUD printed
		// "1/1" instead of "1/20". The off-state "…/18" is the client's own
		// `farmCapacity - 2` and is not driven by any packet.
		// FROZEN v42 -- 六段一个都不能少：U32 result / U8 talking / U8 type /
		// U8 max / U8 x / STR name。少写 3 个字节客户端就会把字符串长度 dword
		// 当成 type 字节吃掉，HUD 农场名立刻被净空（v38 的现象）。
		private static byte[] FarmTalkingModeBody(int farmUnique, int maxUsers, bool talking, string title)
		{
			// ★ FROZEN -- farmtalktype 已固化（2026-12-05 02:00）
			//   这份 body 是 {result, talking, talkType, maxUsers, talking, title}
			//   六段，一段都不能少（见文件顶部 FROZEN v42 的守卫说明）。
			//   talkType 恒 1；写 <1 会让客户端判成非法类型，整块聊天农场面板不画。
			const int talkType = 1;
			if (maxUsers < 2 || maxUsers > FarmMaxPlayers)
			{
				maxUsers = FarmMaxOf(farmUnique);
			}
			TlWriter ack = TlWriter.Bare(64);
			ack.U32(0);
			ack.U8(talking ? 1 : 0);
			ack.U8(talkType);
			ack.U8(maxUsers);
			ack.U8(talking ? 1 : 0);
			ack.Ansi(title ?? "");
			return ack.Payload();
		}

		private static byte[] FarmWrap(int farmOp, byte[] fields)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.FARM_ENVELOPE_ACK);
			TlWriter op = TlWriter.Bare(4);
			TlOpcode.Write(op, farmOp);
			w.Bytes(op.Payload());
			if (fields != null && fields.Length > 0)
			{
				w.Bytes(fields);
			}
			return w.Payload();
		}

		private static int SendLicenseClears(NetworkStream stream, TlLink link, TlDb db, int userNum, int type)
		{
			List<KeyValuePair<int, int>> cleared = db.LicenseClears(userNum, type);
			TlWriter info = new TlWriter((int)TlAgentPacket.LICENSE_GET_LICENSE_MISSION_INFO_ACK).U32(0).U32((uint)type).U32(cleared.Count);
			foreach (KeyValuePair<int, int> row in cleared)
			{
				info.U32(row.Key).U32(row.Value);
			}
			Send(stream, link, info.Payload());
			return cleared.Count;
		}

		private static void WriteRoomGear(TlWriter w, TlCharacter me)
		{
			List<KeyValuePair<int, List<KeyValuePair<int, int>>>> attrs = me != null && Database != null
				? Database.UserItemAttrs(me.Id)
				: new List<KeyValuePair<int, List<KeyValuePair<int, int>>>>();
			HashSet<int> withAttr = new HashSet<int>();
			foreach (KeyValuePair<int, List<KeyValuePair<int, int>>> item in attrs)
			{
				withAttr.Add(item.Key);
			}
			List<TlItem> gear = new List<TlItem>();
			if (me != null && me.Items != null)
			{
				foreach (TlItem it in me.Items)
				{
					bool functional = it.FdPosition > 100 && it.FdPosition != 106;
					if (functional && (it.Equipped || withAttr.Contains(it.ItemNum)))
					{
						gear.Add(it);
					}
				}
			}
			w.U32(gear.Count);
			foreach (TlItem it in gear)
			{
				w.U16(0).U16(it.FdPosition).U16(it.FdItemKind).U32(it.ItemNum);
				w.U64(0).U32(2).U8(0).U8(0).U8(0).U8(0).U8(0).U8(1);
			}
			w.U32(attrs.Count);
			int attrCount = 0;
			foreach (KeyValuePair<int, List<KeyValuePair<int, int>>> item in attrs)
			{
				w.U32(item.Key).U32(item.Value.Count);
				foreach (KeyValuePair<int, int> row in item.Value)
				{
					w.U16(row.Key).U32(row.Value);
					attrCount++;
				}
			}
			TlLog.Info("room gear items " + gear.Count + " attrs " + attrCount);
		}

		private static byte[] EnterMadeRoom(int gameKind, int maxUsers, int roomId, int map, string title, bool team, bool tread, bool item, int myIndex)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.ENTER_ROOM_ACK);
			w.U32(0).U8(gameKind).U32(0).String(title).U8(maxUsers).String("").U32(0).U32(roomId).U8(myIndex).U16(map).U32(0);
			w.Bool(team).Bool(tread).Bool(item).U32(0).U32(0);
			return w.Payload();
		}

		private static byte[] EnterChannelRoom(int gameKind, int maxUsers, int roomId, int map, string name)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.ENTER_ROOM_ACK);
			w.U32(0).U8(gameKind).U32(0).String(name).U8(maxUsers).String("").U32(0).U32(roomId).U8(0).U16(map).U32(0);
			w.Bool(false).Bool(false).Bool(false).U32(0).U32(0);
			return w.Payload();
		}

		private static byte[] EnterFarmRoom(int roomId, int farmUnique, string name, TlCharacter me, int myIndex)
		{
			// roomId goes into the room-id field, farmUnique into the WriteFarm block.
			// The client compares farmUnique against its own farm number (its account id)
			// to decide whether the farm menus are usable, so these two must not be mixed.
			TlWriter w = new TlWriter((int)TlAgentPacket.ENTER_ROOM_ACK);
			// The U8 right after the room name is the room capacity the HUD prints as
			// "users/max". It used to be the hard-coded 20 even when the player had
			// created a talking farm with a different size, so honour the stored value.
			//
			// v41: the client does NOT print that byte verbatim. A farm whose stored
			// limit is 20 renders "1/18", so it either reserves two slots (owner +
			// helper) or clamps to its own constant.
			//
			// ★ FROZEN -- farmroommax 键已固化（2026-12-05 02:00）
			//   原来这里有三条分支：auto（发 FarmMaxOf）/ +N / -N（相对增减）/ 绝对值。
			//   那三条是为了验证「预留两个槽位」假说而临时加的，只需 auto 一条：
			//   客户端自己会做 +2 的换算，服务端再补一次就成了 20+2=22 被钳到 20 以下。
			//   现在恒发 FarmMaxOf(farmUnique)，friendopt.ini 里写 farmroommax 已无效。
			int roomMax = FarmMaxOf(farmUnique);
			TlLog.Info("farm room enter farm=" + farmUnique + " room=" + roomId
				+ " storedMax=" + FarmMaxOf(farmUnique) + " hudMax=" + roomMax);
			w.U32(0).U8(53).U32(0).String(name).U8(roomMax).String("").U32(0).U32(roomId).U8(myIndex).U16(0).U32(0);
			w.Bool(false).Bool(false).Bool(false).U32(0).U32(0);
			WriteFarm(w, farmUnique, name);
			w.U8(0).U8(0).U8(0).String("");
			return w.Payload();
		}

		private static byte[] NewRoomUser(int farmId, string name, TlCharacter me, int slot, byte[] udp)
		{
			byte[] look = me != null ? Appearance(me) : new byte[34];
			byte[] addr = new byte[48];
			if (udp != null && udp.Length == 48)
			{
				Buffer.BlockCopy(udp, 0, addr, 0, 48);
			}
			// Park and the minigame channels try a direct address for 60 seconds before relay.
			// Pointing every address at the relay makes that first send arrive immediately.
			byte[] relay = RelayAddress();
			Buffer.BlockCopy(relay, 0, addr, 0, 16);
			Buffer.BlockCopy(relay, 0, addr, 16, 16);
			Buffer.BlockCopy(relay, 0, addr, 32, 16);
			TlWriter w = new TlWriter((int)TlAgentPacket.NEW_ROOM_USER_ACK);
			w.U32(farmId).U8(slot).Bytes(addr).String(name).String("").U8(0).Bool(false).Bytes(look);
			// The dword after the appearance is the exp the room rank icon turns into a mark.
			int exp = me != null ? me.Experience : 0;
			w.U32(exp).U8(0).U8(0).U8(0).U32(0).Zeros(8).Zeros(88).U8(0);
			WriteRoomGear(w, me);
			WriteFarm(w, farmId, name);
			w.Bool(false);
			return w.Payload();
		}

		private static ulong ItemDeadline(Session session, int days)
		{
			ulong anchor = session.ClockAnchor != 0 ? session.ClockAnchor : (ulong)DateTime.UtcNow.ToFileTimeUtc();
			if (days <= 0)
			{
				// An item whose description carries no lease is permanent. It used
				// to fall back to StarterLeaseDays (30), so every such item died a
				// month after it was granted - which is exactly how the 110 expired
				// rows in tblavataruser were produced.
				return anchor + PermanentLeaseMs;
			}
			return anchor + (ulong)days * 86400000UL;
		}

		// ---- client clock --------------------------------------------------
		// The client prints every timestamp with the machine's own localtime and
		// shows value 0 as 1970年01月01日 09時00分, which is epoch zero in JST -
		// so this build is a JST (UTC+9) client and it wants true unix
		// milliseconds. Sending 0 is what produced every 1970 in the profile;
		// the fix is to actually fill the fields, not to shift them.
		//
		// FROZEN v45 -- tzoffset 已固化进源码，friendopt.ini 里的 tzoffset 键
		//               已删除（2026-11-25 23:40）。
		//
		// 固化值 = 0（不做任何偏移）。客户端是 JST(UTC+9)，它要的就是
		// 【真实 unix 毫秒】，所以 0 是正确的；所有 1970 都是因为字段没填，
		// 不是时区问题。
		//
		// ★ 这个值一旦非 0，会静默偏移**每一个回包里的每一个时间戳**
		//   （资料卡 / 农场 / 聊天 / 好友上线时间全都受影响），而且极难溯源。
		//   真要校时，改下面这一处，不要在别处逐包加偏移。
		private static long TzOffsetMs()
		{
			return 0L;
		}

		private static long NowUnixMs()
		{
			return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + TzOffsetMs();
		}

		// obj+0xA0, 88 bytes, copied verbatim by 0x921430. The reference
		// server's GetUserInfo.cs writes this exact run of fields between the
		// two strings and lastLogout, and the client's own copy constructor
		// (0x9214C0: u32 at +0x00, 8 dwords at +0x04, u16 at +0x24, a 48-byte
		// sub-object at +0x28) lines up with it byte for byte:
		//
		//   +0x00 i32 couplenum         +0x04 i32 0
		//   +0x08 i64 createtime        +0x10 i64 0
		//   +0x18 i64 ringChangedTime   +0x20 i64 -1
		//   +0x28 i32 coupleLevel       +0x2C i32 -1
		//   +0x30 i64 0                 +0x38 i32 accumulateExp
		//   +0x3C i32 0                 +0x40 u8 0 (+3 pad)
		//   +0x44 i32 emblemCount       +0x48 i64 0
		//   +0x50 i64 guildNum
		//   ------------------------------------------------------------
		//   0x58 = 88 bytes exactly.
		//
		// It used to be 88 zero bytes, which is why the couple / guild rows in
		// the profile were blank and any date carried by this block read 1970.
		private static void WriteGameInfo(TlWriter w, long nowMs, bool sentinel)
		{
			// v26: `sentinel` is what crashed the farm-owner card. With the real
			// timestamps in place (v22) the tail of this block became
			//     ... now | 0 | now | FF FF FF FF FF FF FF FF
			// and the client killed the connection the instant it rendered the
			// card. The 16:37 build wrote all zeros here and the card opened
			// fine 2/2 times, so the FF run (+0x20 = ulong.MaxValue, "never
			// married") is the prime suspect: the window formats that member as
			// a date and 0xFFFFFFFFFFFFFFFF is year ~60056.
			// friendopt.ini: cardtime=zero -> sentinel off, timestamps off
			//                 cardtime=safe -> sentinel off, timestamps on
			//                 cardtime=full -> both on (the crashing build)
			ulong now = (ulong)Math.Max(0, nowMs);
			w.U32(0);                                        // +0x00 couplenum
			w.U32(0);                                        // +0x04
			w.U64(now);                                      // +0x08 createtime
			w.U64(0);                                        // +0x10
			w.U64(now);                                      // +0x18 ringChangedTime
			w.U64(sentinel ? ulong.MaxValue : 0UL);          // +0x20 -1 (never married)
			w.U32(0);                                        // +0x28 coupleLevel
			w.U32(sentinel ? uint.MaxValue : 0u);            // +0x2C -1
			w.U64(0);                                        // +0x30
			w.U32(0);                                        // +0x38 accumulateExp
			w.U32(0);                                        // +0x3C
			w.U8(0).Zeros(3);                                // +0x40
			w.U32(0);                                        // +0x44 emblemCount
			w.U64(0);                                        // +0x48
			w.U64(0);                                        // +0x50 guildNum
		}

		// 100 years, in milliseconds. "Permanent" for every practical purpose,
		// still small enough that anchor + it cannot overflow a ulong FILETIME.
		//
		// FROZEN v37 -- 道具期限修复的一部分，不要调回 30 天。
		private const ulong PermanentLeaseMs = 36500UL * 86400000UL;

		private static int _itemLeaseStrict = -1;

		private static bool ItemLeaseStrict()
		{
			if (_itemLeaseStrict < 0)
			{
				_itemLeaseStrict = FriendOpt("itemlease", "keep").Trim().ToLowerInvariant() == "strict" ? 1 : 0;
			}
			return _itemLeaseStrict == 1;
		}

		private static ulong ItemDeadlineFromExpire(Session session, long expireUnix)
		{
			ulong anchor = session.ClockAnchor != 0 ? session.ClockAnchor : (ulong)DateTime.UtcNow.ToFileTimeUtc();
			if (expireUnix <= 0)
			{
				// No expiry in the DB means the item is permanent. It used to be
				// turned into "now + 30 days", which quietly re-expired every
				// permanent item a month later.
				return anchor + PermanentLeaseMs;
			}
			DateTime clockAt = session.ClockAtUtc == default(DateTime) ? DateTime.UtcNow : session.ClockAtUtc;
			long elapsed = new DateTimeOffset(DateTime.SpecifyKind(clockAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
			long remain = expireUnix * 1000L - elapsed;
			if (remain < 1000L)
			{
				// The stored expiry is already in the past. tblavataruser and
				// tblavatarusercharacter both hold rows stamped 2026-10-09 with
				// a 30 day lease, i.e. 2026-11-08 - long gone - and the old code
				// clamped the remainder to one second, so the client painted
				// 「使用期限已満了」 over 110 items the moment the player logged in.
				//
				// Those leases were written by this server's own defaults, not
				// bought by the player, so the default is to keep them rather
				// than delete them. friendopt.ini:
				//   itemlease=keep   (default) already-expired rows become permanent
				//   itemlease=strict really expire them (one second, then gone)
				remain = ItemLeaseStrict() ? 1000L : (long)PermanentLeaseMs;
			}
			return anchor + (ulong)remain;
		}

		private static ulong GiftDate(DateTime when)
		{
			if (when.Year < 1970)
			{
				return 0;
			}
			DateTime wall = DateTime.SpecifyKind(when, DateTimeKind.Utc);
			long unixMs = new DateTimeOffset(wall).ToUnixTimeMilliseconds();
			long shown = unixMs - 32400000L;
			return shown < 0 ? 0UL : (ulong)shown;
		}

		private static int FortuneItem(int kind)
		{
			if (kind == 2)
			{
				return 1868;
			}
			if (kind == 3)
			{
				return 1870;
			}
			return 1866;
		}

		private static uint FloatBits(int kind)
		{
			float value = kind;
			return BitConverter.ToUInt32(BitConverter.GetBytes(value), 0);
		}

		private static void SendUserItemAttrs(NetworkStream stream, TlLink link, TlDb db, int userNum)
		{
			List<KeyValuePair<int, List<KeyValuePair<int, int>>>> attrs = db.UserItemAttrs(userNum);
			TlWriter attr = new TlWriter((int)TlAgentPacket.GET_USER_ITEM_ATTR_ACK).U32(0).U32(attrs.Count);
			int attrCount = 0;
			foreach (KeyValuePair<int, List<KeyValuePair<int, int>>> item in attrs)
			{
				attr.U32(item.Key).U32(item.Value.Count);
				foreach (KeyValuePair<int, int> row in item.Value)
				{
					attr.U16(row.Key).U32(row.Value);
					attrCount++;
				}
			}
			attr.U32(0);
			Send(stream, link, attr.Payload());
			TlLog.Info("item attr items " + attrs.Count + " attrs " + attrCount);
		}

		private static byte[] ItemRecord(int opcode, TlCatalogueItem desc, int itemNum, ulong deadline, bool worn, int character = -1)
		{
			int position = desc != null ? desc.FdPosition : 0;
			bool functional = position > 100 && position != 106;
			int shown = functional ? 0 : (character >= 0 ? character : (desc != null ? desc.FdCharacter : 0));
			TlWriter w = new TlWriter(opcode);
			w.U16(shown).U16(position).U16(0).U32(itemNum);
			w.U64(deadline).U32(2).U8(0).U8(0).U8(0).U8(0).U8(0).U8(functional || worn ? 1 : 0);
			return w.Payload();
		}

		private static byte[] CapsuleStock(TlDb db, int machine)
		{
			List<TlCapsulePrize> prizes = db.CapsulePrizes(machine);
			TlWriter list = new TlWriter(466).U32(machine).U32(prizes.Count);
			foreach (TlCapsulePrize prize in prizes)
			{
				int stock = prize.Count > 0 ? prize.Count : 0;
				int max = prize.Max > stock ? prize.Max : (stock > 0 ? stock : 1);
				list.U32(prize.Index).U32(prize.ItemNum).U32(stock).U32(max);
			}
			return list.Payload();
		}

		private static byte[] ActiveFuncItems(TlDb db, Session session)
		{
			TlCharacter me = Current(db, session);
			List<TlItem> items = me != null ? me.Items : new List<TlItem>();
			HashSet<int> withAttr = new HashSet<int>();
			if (me != null)
			{
				foreach (KeyValuePair<int, List<KeyValuePair<int, int>>> item in db.UserItemAttrs(me.Id))
				{
					withAttr.Add(item.Key);
				}
			}
			TlWriter w = new TlWriter((int)TlAgentPacket.GET_ACTIVE_FUNC_ITEM_ACK__77).U32(0).U32(items.Count);
			List<int> applied = new List<int>();
			foreach (TlItem it in items)
			{
				bool functional = it.FdPosition > 100 && it.FdPosition != 106;
				bool apply = functional && (it.Equipped || withAttr.Contains(it.ItemNum));
				int shown = functional ? 0 : it.FdCharacter;
				if (apply)
				{
					applied.Add(it.ItemNum);
				}
				w.U16(shown).U16(it.FdPosition).U16(it.FdItemKind).U32(it.ItemNum);
				w.U64(ItemDeadlineFromExpire(session, it.ExpireUnix)).U32(2).U8(0).U8(0).U8(0).U8(0).U8(0).U8(apply ? 1 : 0);
			}
			TlLog.Info("active func items " + items.Count + " applied " + string.Join(",", applied.ConvertAll(n => n.ToString()).ToArray()));
			return w.Payload();
		}

		private static byte[] ItemList(Session session, int avatarKind, List<TlItem> items)
		{
			TlWriter w = new TlWriter((int)TlAgentPacket.GET_ITEM_LIST_ACK).U16(avatarKind).U32(0).U16(items.Count);
			foreach (TlItem it in items)
			{
				bool functional = it.FdPosition > 100 && it.FdPosition != 106;
				int shown = functional ? 0 : (it.FdCharacter == 0 && avatarKind > 0 ? avatarKind : it.FdCharacter);
				w.U16(shown).U16(it.FdPosition).U16(0).U32(it.ItemNum);
				w.U64(ItemDeadlineFromExpire(session, it.ExpireUnix)).U32(2).U8(0).U8(0).U8(0).U8(0).U8(0).U8(functional || it.Equipped ? 1 : 0);
			}
			return w.Payload();
		}

		private static byte[] ServerSettings(TlDb db)
		{
			// ==================================================================
			// FROZEN v120 -- 农场门禁（CheckFarmPeirod）修复固化（2026-12-05 实测通过）
			//
			// 客户端 0x93D7A0 GetUserSystemInfo(key, default) 查设置表；缺
			// CheckFarmPeirod 时回退默认 "1"（0xb05ca4）→ atoi=1 → 农场过期
			// 检查开启 → 0x805A08 / 0x805B47 两处 0x804B10 打开
			// gui\farm\FarmTicketBuy.gui —— 该 gui 在本版从未被引用（拿
			// 2012/2013 版资源补进去显示韩文，证实是死路径）。
			//
			// 三个实测根因（v116..v119 逐字节反汇编，详见下方 v119 段）：
			//   v116: periodB(+0x50) 是生成日期槽（0x804302 格式化），
			//         periodA(+0x48) 是过期闸门（0x8059E4 唯一比较点）。
			//   v117: userNum 复用时需对账农场行 name/created（已另处固化）。
			//   v119: op23(SERVER_SETTING_INFO) 的 handler 是 0x9541B2，
			//         包格式 = U32 count + (STR key + STR value)×N，
			//         【没有 TYPE 字段】；v37 加 U32(1)、v118 改 U32(3)
			//         都让整包错位，CheckFarmPeirod=0 从未生效。
			//
			// 固化：CheckFarmPeirod 恒写 "0"（关掉过期检查），表中的同名行
			// 无条件覆盖、缺失则无条件补上；包体绝不带 TYPE 字段。
			// friendopt.ini 的 farmperiod 键已于 v99 删除，写进去无效。
			// ==================================================================
			const string CheckFarmPeriodValue = "0";
			List<KeyValuePair<string, string>> rows = new List<KeyValuePair<string, string>>();
			bool hasPeriod = false;
			foreach (KeyValuePair<string, string> row in db.ClientSettings)
			{
				if (string.Equals(row.Key, "CheckFarmPeirod", StringComparison.OrdinalIgnoreCase))
				{
					hasPeriod = true;
					rows.Add(new KeyValuePair<string, string>(row.Key, CheckFarmPeriodValue));
				}
				else
				{
					rows.Add(row);
				}
			}
			if (!hasPeriod)
			{
				rows.Add(new KeyValuePair<string, string>("CheckFarmPeirod", CheckFarmPeriodValue));
			}
			// ------------------------------------------------------------------
			// FROZEN v119 -- 包里【绝对不能有 TYPE 字段】（2026-12-05 16:5x
			// 逐字节实证，推翻 v37/v118）：
			//
			// 服务端发的是 SERVER_SETTING_INFO = op23。客户端跳转表
			// 0x963E40 的 op23 表项 = 0x9541B2（不是 0x954379！那是 op24
			// SERVER_SETTING_INFO_CHANGED 的 handler，之前一直看错函数）。
			//
			// op23 handler 0x9541B2 的包格式（完整反汇编）：
			//   0x9541BD 读 U32 count
			//   0x954200 循环：0x954209 call 0x919560 -> STR key (u32 长度前缀)
			//                 0x954217 call 0x919560 -> STR value
			//                 0x95428B call 0x403B20 -> 写入 [esi+0x1EFB0] map
			//   循环体里【没有任何 TYPE/U32 字段】。
			//   handler 收尾 0x954308 自己调 0x93D7A0(GetUserSystemInfo) 查询
			//   刚写进去的表 -> 证实这张表就是查 CheckFarmPeirod 的那张。
			//   （0x919560 读 u32 长度，TlWriter.String() 格式正确；老
			//   ServerSettingHolder 的 u16 WriteBIG5Fixed_shortSize 是另一个
			//   协议层，不适用这里。）
			//
			// v37 加的 U32 TYPE=1（v118 改成 3）被客户端当成第一个 key 的
			// 长度前缀：整个包从第一字节起错位，所有设置（包括
			// CheckFarmPeirod=0）全部解析成垃圾 -> GetUserSystemInfo 回退
			// default "1" -> ebx=1 -> 过期检查开启 -> 0x805A08/0x805B47
			// 两处 FarmTicketBuy.gui 死路径全开。
			// ------------------------------------------------------------------
			TlWriter w = new TlWriter((int)TlAgentPacket.SERVER_SETTING_INFO).U32(rows.Count);
			foreach (KeyValuePair<string, string> row in rows)
			{
				// FROZEN v119 -- 只发 STR key + STR value，绝无 TYPE。
				w.String(row.Key).String(row.Value ?? "");
			}
			TlLog.Info("server settings " + rows.Count + " rows, CheckFarmPeirod="
				+ CheckFarmPeriodValue
				+ " keys=[" + string.Join(",", rows.ConvertAll(
					delegate(KeyValuePair<string, string> kv) { return kv.Key + "=" + kv.Value; }).ToArray()) + "]");
			return w.Payload();
		}

		private static void SendServerTime(NetworkStream stream, TlLink link, Session session, TlDb db, bool withSeed)
		{
			TlCharacter me = Current(db, session);
			ulong clock = (ulong)DateTime.UtcNow.ToFileTimeUtc();
			if (session.ClockAnchor == 0)
			{
				session.ClockAnchor = clock;
				session.ClockAtUtc = DateTime.UtcNow;
			}
			TlWriter w = new TlWriter((int)TlAgentPacket.SERVER_TIME);
			w.U32((uint)(session.AccountId ?? 0));
			if (withSeed && !session.SeedConsumed)
			{
				w.I32(Seed);
			}
			int exp = me != null ? me.Experience : 0;
			w.U32(me != null ? me.Money : 0).U32(HellEntryLicense).U32(exp).U32(0);
			if (withSeed)
			{
				TlLog.Info("rank exp " + exp);
			}
			w.U32((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
			w.Zeros(88).U8(0).Zeros(8).U8(0).U8(0).U64(session.ClockAnchor);
			w.Bytes(RelayAddress());
			w.Bool(false).U32(0);
			Send(stream, link, w.Payload());
		}

		private static byte[] RelayAddress()
		{
			byte[] o = new byte[16];
			string host = string.IsNullOrEmpty(AdvertisedHost) ? "127.0.0.1" : AdvertisedHost;
			IPAddress ip;
			if (!IPAddress.TryParse(host, out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
			{
				ip = IPAddress.Parse("127.0.0.1");
			}
			byte[] addr = ip.GetAddressBytes();
			int port = RelayPort;
			o[0] = 2;
			o[2] = (byte)(port >> 8);
			o[3] = (byte)port;
			Buffer.BlockCopy(addr, 0, o, 4, 4);
			return o;
		}

		private static TlCharacter Current(TlDb db, Session session)
		{
			return Current(db, session, true);
		}

		private static TlCharacter Current(TlDb db, Session session, bool playedModel)
		{
			if (session.AccountId == null)
			{
				return null;
			}
			List<TlCharacter> list = db.ListCharacters(session.AccountId.Value);
			TlCharacter found = null;
			if (session.CharacterSetNum != null)
			{
				foreach (TlCharacter row in list)
				{
					if (row.CreatorSetNum == session.CharacterSetNum.Value)
					{
						found = row;
						break;
					}
				}
			}
			TlCharacter ch = found ?? (list.Count > 0 ? list[0] : null);
			if (ch == null || !playedModel)
			{
				return ch;
			}
			if (session.PlayedModel != null && session.PlayedModel.Value > 0)
			{
				ch.ModelId = session.PlayedModel.Value;
			}
			return ch;
		}

		private static void RememberModel(TlDb db, Session session, TlCharacter me, int model)
		{
			session.PlayedModel = model;
			if (me == null || session.AccountId == null)
			{
				return;
			}
			me.ModelId = model;
			foreach (TlItem it in me.Items)
			{
				if (it.FdPosition != 0)
				{
					continue;
				}
				bool on = it.FdCharacter == model;
				if (it.Equipped != on)
				{
					db.SetItemWorn(session.AccountId.Value, it.ItemNum, on);
					it.Equipped = on;
				}
			}
		}

		private static void ApplySuit(TlDb db, Session session, TlCharacter me, byte[] raw)
		{
			if (me == null || raw == null || raw.Length < 34 || session.AccountId == null)
			{
				return;
			}
			ushort[] words = new ushort[17];
			for (int i = 0; i < 17; i++)
			{
				words[i] = (ushort)(raw[i * 2] | (raw[i * 2 + 1] << 8));
			}
			int worn = 0;
			for (int pos = 1; pos <= 9; pos++)
			{
				int style = words[pos];
				if (style == 65535)
				{
					continue;
				}
				if (style == 0)
				{
					foreach (TlItem it in me.Items)
					{
						if (it.FdPosition != pos || !it.Equipped)
						{
							continue;
						}
						if (it.FdCharacter != 0 && it.FdCharacter != me.ModelId)
						{
							continue;
						}
						db.SetItemWorn(session.AccountId.Value, it.ItemNum, false);
						it.Equipped = false;
					}
					continue;
				}
				TlItem match = null;
				foreach (TlItem it in me.Items)
				{
					if (it.FdPosition != pos || it.FdItemKind != style)
					{
						continue;
					}
					if (it.FdCharacter != 0 && it.FdCharacter != me.ModelId)
					{
						continue;
					}
					match = it;
					if (it.Equipped)
					{
						break;
					}
				}
				if (match == null)
				{
					TlLog.Info("suit slot " + pos + " kind " + style + " not owned");
					continue;
				}
				foreach (TlItem other in me.Items)
				{
					if (other.ItemNum == match.ItemNum || other.FdPosition != pos || !other.Equipped)
					{
						continue;
					}
					if (other.FdCharacter != 0 && other.FdCharacter != me.ModelId)
					{
						continue;
					}
					db.SetItemWorn(session.AccountId.Value, other.ItemNum, false);
					other.Equipped = false;
				}
				if (!match.Equipped)
				{
					db.SetItemWorn(session.AccountId.Value, match.ItemNum, true);
					match.Equipped = true;
				}
				worn++;
			}
			TlLog.Info("suit model " + me.ModelId + " worn " + worn);
		}

		private static byte[] UserInfo(TlDb db, Session session, string asked)
		{
			byte[] body = UserInfoBody(db, session, asked);
			TlWriter w = new TlWriter((int)TlAgentPacket.GET_USER_INFO_ACK);
			w.Bytes(body);
			return w.Payload();
		}

		/// <summary>
		/// The bare GET_USER_INFO body, without the 111 opcode.
		///
		/// The farm HUD reuses the exact same layout: clicking the farm master
		/// sends farm op 100 (one u32 user number) and the client parses the
		/// answer at 0x952740 (farm op 101):
		///   0x952750 vtbl+0xC u32   -> result, must be 0 or it takes 0x9528B9
		///   0x952780 0x919560 STR
		///   0x95278F 0x919560 STR
		///   0x9527A3 vtbl+0xC u32
		///   0x9527B5 vtbl+0xC u32
		///   0x9527C7 vtbl+0xC 0x22  -> 34 byte appearance
		///   0x9527D4 0x919560 STR
		///   0x9527E3 0x919560 STR
		///   0x9527F7 vtbl+0xC u32
		///   0x952809 vtbl+0xC 0x58  -> 88 byte game block
		///   ...
		/// i.e. byte for byte what 111 carries, so both share this builder.
		/// </summary>
		private static byte[] UserInfoBody(TlDb db, Session session, string asked)
		{
			// The book ("TalesBook") opens for another player but stayed closed
			// for the player's own character. The client asks for itself with an
			// empty nickname, and FindOnline("") always returned null, so the
			// reply carried an empty name and the window refused to build.
			// Resolve "me" from the session instead of the live-name index.
			TlCharacter self = Current(db, session);
			string myNick = self != null && self.Nickname != null ? self.Nickname : "";
			bool isSelf = asked == null || asked.Length == 0
				|| (myNick.Length > 0 && string.Equals(asked, myNick, StringComparison.OrdinalIgnoreCase));
			TlCharacter ch = isSelf ? self : FindOnline(db, asked);
			if (ch == null && !isSelf && db != null && !string.IsNullOrEmpty(asked))
			{
				// Offline players were dropped here: FindOnline only walks the
				// live sessions, so a friend who is not connected produced a
				// reply whose user number, appearance and stats were all zero
				// (hex dump: ...00-00-00-00-00-00-00-00-05-00-00-00 "test2").
				// The client then had nothing to look the name up by, which is
				// why the name box stayed empty even though the two nickname
				// strings were on the wire. Fall back to the stored row.
				ch = db.FindByNickname(asked);
			}
			string shown = ch != null && !string.IsNullOrEmpty(ch.Nickname) ? ch.Nickname : (asked ?? "");
			byte[] look = ch != null ? Appearance(ch) : new byte[34];
			// One timestamp for the whole reply: 座席時間 / 最終ログイン / the
			// USERINFO pair all read the same "now". Filling them is what stops
			// the window from printing 1970年01月01日 09時00分.
			//
			// v26: but filling them is also what started crashing the window.
			// Byte-for-byte comparison of the same 278-byte reply:
			//   16:37 build -> ... 16-00-00-00 | 00 x N              -> card opened
			//   18:26 build -> ... 16-00-00-00 | 00 x N | now | 0 |
			//                   now | FF FF FF FF FF FF FF FF      -> disconnect
			// So this is now a hot switch, default = the 16:30 behaviour.
			//   cardtime=safe (default) timestamps on,  sentinel off
			//   cardtime=zero           timestamps off, sentinel off
			//   cardtime=full           timestamps on,  sentinel on  (crashes)
			//
			// "zero" was the default only because v26 blamed the timestamps for a
			// crash. The real culprit was the +0x20 sentinel (ulong.MaxValue, which
			// the window formats as year ~60056); "safe" keeps that at 0 and fills
			// every other timestamp, so the card no longer prints 1970 while still
			// opening cleanly.
			// FROZEN v37 -- 默认必须是 safe。zero 会让资料卡时间字段真的是 0，
			// 客户端按 unix 毫秒格式化就成了「1970年01月01日 09時00分」。
			// full 会在 +0x20 写 ulong.MaxValue 导致闪退（v22/v24 的真凶）。
			string cardTime = FriendOpt("cardtime", "safe");
			long nowMs = cardTime == "zero" ? 0L : NowUnixMs();
			bool sentinel = cardTime == "full";
			TlWriter w = TlWriter.Bare(320);
			// GET_USER_INFO_ACK (111) layout, read back from the client's own
			// parser at 0x95515C. Every field lands in one big struct based at
			// ebp-0x112C, so the offsets below are that struct's members - and
			// they prove the wire order is NOT (nick, guild):
			//
			//   0x95518C 0x919560 STR -> [ebp-0x1110] = obj+0x1C
			//   0x9551A1 0x919560 STR -> [ebp-0x112C] = obj+0x00
			//   0x9551AF 0x920270 u32 -> obj+0x70
			//   0x9551BD 0x920270 u32 -> obj+0x74
			//   0x9551CB 0x9194B0 [34]-> obj+0x78   appearance
			//   0x9551D9 0x919560 STR -> obj+0x38
			//   0x9551E7 0x919560 STR -> obj+0x54
			//   0x9551F5 0x920270 u32 -> obj+0x9C
			//   0x955203 0x921430 [88]-> obj+0xA0   game block
			//   0x955211 u32 -> obj+0x160 / 0x9551F u32 -> obj+0x164 / 0x95512D u32 -> obj+0x168
			//   0x95523B 0x9194C0 [8]  -> obj+0x170
			//   0x955249 u32 -> obj+0x1F0 / 0x955257 u32 -> obj+0x1F4
			//   0x955263 0x919970      -> obj+0xF8   USERINFO, 0x64 bytes
			//   0x955271 0x919540 u8   -> profile present flag
			//   0x955286 0x9312B0      -> obj+0x178  profile body
			//
			// obj+0x00 is the first member of a user-info struct, i.e. the
			// nickname, and it is filled by the SECOND string on the wire.
			// FROZEN v122 -- 原来这里读 friendopt.ini uinick（both/swap/all）。
			// 三个值实测无差异，固化 both：第一格(slotA)与昵称格(slotB)都写昵称，
			// 后两格(slotC/D)留空 —— 昵称一定显示，且不往多余格位塞字。
			// 客户端把第一个字符串读入结构 +0x1C、第二个读入 +0x00（昵称位）。
			string slotA = shown;                             // obj+0x1C
			string slotB = shown;                             // obj+0x00  nickname
			string slotC = "";                                // obj+0x38
			string slotD = "";                                // obj+0x54
			int level = ch != null && ch.Experience > 0 ? ch.Experience : 0;
			int model = ch != null ? ch.ModelId : 0;
			w.U32(0);                                  // kind = full info
			w.String(slotA);                           // obj+0x1C
			w.String(slotB);                           // obj+0x00  nickname
			w.U32(level);                              // obj+0x70
			w.U32(model);                              // obj+0x74
			w.Bytes(look);                             // obj+0x78  34 bytes
			w.String(slotC).String(slotD);             // obj+0x38 / +0x54
			w.U32(0);                                  // obj+0x9C
			WriteGameInfo(w, nowMs, sentinel);         // obj+0xA0  game block, 88 bytes
			w.U32(0).U32(0).U32(0);                    // obj+0x160..0x168
			w.U64((ulong)Math.Max(0, nowMs));          // obj+0x170  last logout
			w.U32(0).U32(0);                           // obj+0x1F0 / 0x1F4
			// USERINFO block at obj+0xF8 - this is the 0x64-byte FARM struct that
			// 0x919970 deserializes (same reader as 334 sub 18), NOT a free-form
			// user block. Its members are the ones WriteFarm documents:
			//   +0x00 farmUniqueNum / +0x10 name / +0x2C notice
			//   +0x48 period start / +0x50 period end / +0x58 public flag
			//
			// This is the field the TalesBook "go to farm" button reads. It used
			// to be filled with `nowMs`, which is 0 whenever cardtime=zero (the
			// default), so the card printed 農場利用期限 1970年01月01日 09時00分
			// and the button answered ファーム利用期限が満了しました - while
			// entering by nickname worked, because that path never looks here.
			int cardFarm = ch != null ? ch.Id : 0;
			string cardFarmName = FarmNameOf(cardFarm, shown);
			ulong cardDeadline = FarmDeadlineUnixMs();
			TlWriter fb = TlWriter.Bare(0x64);
			fb.U32(cardFarm);                          // +0x00 farmUniqueNum
			fb.U32(0);                                 // +0x04
			fb.U32(0);                                 // +0x08
			fb.U32(FarmMapType);                       // +0x0C map type
			fb.Ansi(cardFarmName);                     // +0x10 farm name
			fb.Ansi("");                               // +0x2C notice
			fb.U64(cardDeadline);                      // +0x48 period start
			fb.U64(cardDeadline);                      // +0x50 period end
			fb.Bool(FarmPublicOf(cardFarm));           // +0x58 public
			fb.U8(0);                                  // +0x59
			fb.U32(0);                                 // +0x5C
			fb.U32(0);                                 // +0x60
			byte[] farmBlock = fb.Payload();
			if (FarmDiag())
			{
				TlLog.Info("card farm block farm=" + cardFarm + " name='" + cardFarmName
					+ "' deadline=" + cardDeadline + " len=" + farmBlock.Length
					+ " hex=" + HexOf(farmBlock, 0, farmBlock.Length));
			}
			w.Bytes(farmBlock);
			// Profile flag + body.
			//
			// The 111 parser reads this at 0x955271 and branches on it:
			//   0x955271 0x919540 BOOL -> flag
			//   0x955276 cmp byte [flag], 1
			//   0x95527D jne 0x95528D   -> push 0xB580EC "Profile Don't be Received"
			//   0x955286 call 0x9312B0  -> parse the body (only when flag == 1)
			//
			// 0x9312B0 reads five u8 flags and those are the five 非公開 toggles
			// the window shows (等級 / 職業 / 状態 / 伴侶 / 家族). Sending zeros
			// made every one of them private. When the gate flag is 1 the reader
			// also takes an 8-byte block, one u8 and three STRs, so those are
			// always supplied - extra bytes are simply ignored when it stops
			// early, and nothing can read past the end of the frame.
			w.U8(1);                                   // profile present
			w.U8(1).U8(1).U8(1).U8(1).U8(1);           // five sections public
			w.Zeros(8);
			w.U8(0);
			w.Ansi("").Ansi("").Ansi("");
			return w.Payload();
		}

		private static TlCharacter FindOnline(TlDb db, string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return null;
			}
			Session found = null;
			lock (SendLock)
			{
				foreach (Live live in Lives)
				{
					if (live.Session != null && string.Equals(live.Name, name, StringComparison.OrdinalIgnoreCase))
					{
						found = live.Session;
						break;
					}
				}
			}
			return found == null ? null : Current(db, found);
		}

		private static byte[] Appearance(TlCharacter ch)
		{
			return Appearance(ch, ch.ModelId);
		}

		private static byte[] Appearance(TlCharacter ch, int model)
		{
			ushort[] words = new ushort[17];
			words[0] = (ushort)model;
			foreach (TlItem it in ch.Items)
			{
				if (!it.Equipped || it.FdPosition < 1 || it.FdPosition > 9)
				{
					continue;
				}
				if (it.FdCharacter != 0 && it.FdCharacter != model)
				{
					continue;
				}
				words[it.FdPosition] = (ushort)it.FdItemKind;
			}
			words[12] = (ushort)ch.CreatorSetNum;
			byte[] raw = new byte[34];
			for (int i = 0; i < 17; i++)
			{
				raw[i * 2] = (byte)words[i];
				raw[i * 2 + 1] = (byte)(words[i] >> 8);
			}
			return raw;
		}

		private static string Hex(TlReader reader)
		{
			int n = reader.Remaining > 32 ? 32 : reader.Remaining;
			if (n <= 0)
			{
				return "";
			}
			byte[] b = reader.Bytes(n);
			return BitConverter.ToString(b);
		}

		/// <summary>Hex dump of an already-built buffer, for offset forensics.</summary>
		private static string HexOf(byte[] buf, int off, int max)
		{
			if (buf == null || off >= buf.Length)
			{
				return "";
			}
			int n = Math.Min(max, buf.Length - off);
			byte[] b = new byte[n];
			Buffer.BlockCopy(buf, off, b, 0, n);
			return BitConverter.ToString(b);
		}

		private static string Name(int op)
		{
			if (Enum.IsDefined(typeof(TlAgentPacket), op))
			{
				return ((TlAgentPacket)op).ToString();
			}
			return "UNK";
		}
	}
}
