using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using MySql.Data.MySqlClient;

namespace TalesLand
{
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
		//      -> 根因：ServerSetting 包每条少了 U32 TYPE，客户端整包丢弃，
		//         CheckFarmPeirod 永远吃 default "1"；而 0x8053C6 就是
		//         `cmp eax,1 / jne` 控制 MSG_CREATE_FARM_OK 的唯一条件。
		//      -> 守卫：ServerSettings() 里每条必须写 w.U32(1)；
		//         farmperiod 必须下发 0。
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
		// 回退开关（只改 friendopt.ini，不用重编）：
		//   弹窗又出现   -> farmperiod=1
		//   真要回收过期 -> itemlease=strict
		// ★ 不要再给 ServerSettings 去掉那个 U32 TYPE，那会让整包设置失效，
		//   连带把上面三条全部打回原形（v29「卡 LOADING」就是它引起的）。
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
		//   group / listrows / rowgroup / rowflag / farmticket / farmjoinpopup /
		//   farmlist / farmplace / farmitems / charlist / sendlog / uinick /
		//   farmcard / grouplist / gname1 / gname2 / farmbook / farmdiag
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

		// v32: the TalesBook / farm collection ("童話書") item list.
		//
		// The book itself is client-side data: tr1.pkg holds
		//   gui\Total\UserBook.gui            + UserBook_FarmListDlg.gui
		//   gui\Total\UserBook_CardBookDlg.gui + UserBook_CardDlg.gui
		//   gui\Total\UserBook_BackGround.gui
		// and tr4.pkg holds the 90 entry definitions
		//   script\EssenNewFarmCollectionInfo.txt   (UTF-16 CSV)
		//     //fdFarmItemDesc,fdCategory,fdCollectionPath,fdDesc,fdModelName
		//     1900,1,"豆畑から収穫可能","...","Pl_field19"
		// i.e. every asset is present, so "the book will not open" was never a
		// missing-resource problem -- it was the server answering 423 with a
		// bare U32(0), i.e. "you have collected 0 entries".
		//
		// Client handler for 424 is 0x955F94 (table base 0x963E38, index 424):
		//   0x955F9D 0x920270  -> u32 count
		//   0x955FBF cmp count, 0 / jbe 0x956030        ; 0 rows = empty book
		//   loop:
		//   0x955FD0 0x920270  -> u32 itemId
		//   0x955FDE 0x919540  -> u8  flag  (0x919540 = cmp al,1 / sete)
		//   0x955FF8 0x931530     builds {u32 itemId; u8 flag;}
		//   0x956020 0x492250     push_back
		//   0x956051 [vtbl+0x300] hands the finished list to the book dialog
		// So the payload is: u32 count, then count * (u32 itemId, u8 flag).
		private static readonly int[] FarmCollectionIds = new int[]
		{
			1900, 2142, 2172, 1901, 2143, 2173, 1902, 2144, 2174, 1903, 2145, 2175,
			1904, 2146, 2176, 1905, 2147, 2177, 1906, 2148, 2178, 1907, 2149, 2179,
			1908, 2150, 2180, 1909, 2151, 2181, 1910, 2152, 2182, 1911, 2153, 2183,
			1912, 2154, 2184, 1913, 2155, 2185, 1914, 2156, 2186, 1915, 2157, 2187,
			1916, 2158, 2188, 1917, 2159, 2189, 1918, 2160, 2190, 1919, 2161, 2191,
			1920, 2162, 2192, 1921, 2163, 2193, 1922, 2164, 2194, 1923, 2165, 2195,
			1924, 2166, 2196, 1925, 2167, 2197, 1926, 2168, 2198, 1927, 2169, 2199,
			1928, 2170, 2200, 1929, 2171, 2201
		};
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
			public int Team;
			public bool Ready;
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
			(int)TlAgentPacket.GET_NEW_QUEST_STATE_REQ, (int)TlAgentPacket.GET_NEW_QUEST_STATE_OK,
			(int)TlAgentPacket.CHALLENGE_SUBJECT_INFO_REQ, (int)TlAgentPacket.CHALLENGE_SUBJECT_INFO_ACK,
			// MY_FARM_COLLECTION_LIST_REQ/OK used to live here (bare U32 0).
			// v32 gives it a real handler -- see FarmCollectionBody.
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
			// v71 -- 本条连接的建立时间（UTC）。登录瞬间客户端会自动重发 370
			// （司書のガイド链 1/5），这时候回 371 FAILED 会弹一条提示，
			// 所以 questrefusegrace 秒内改成「回 372 OK + 补一条 362」。
			public DateTime OpenedAtUtc;
			// v72 -- 本条连接是否已经推过 374 状态批次。
			// 344 大约每 20 秒被客户端问一次，374 只能补一次，
			// 反复推会把任务管理器刷新得一卡一卡的。
			public bool QuestState374Sent;
			// v73 -- 本条连接里已经被「登录自动开始」复位过的任务号。
			// 只复位一次：玩家真的点「接取」时第二次 370 要正常落库。
			public HashSet<int> AutoResumeReset;
		}

		private static void Run(NetworkStream stream, string remote, TlDb db)
		{
			TlLink link = new TlLink();
			Session session = new Session();
			session.OpenedAtUtc = DateTime.UtcNow;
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
						bool inBucket = it.FdCharacter == avatar || it.FdCharacter == 0;
						bool categoryOk = category < 0 || category == 8888 || it.FdPosition == category;
						if (inBucket && categoryOk)
						{
							items.Add(it);
						}
					}
				}
				Send(stream, link, ItemList(session, avatar, items));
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
				// v70 -- 以前这个 opcode 落在下面的 EmptyU32Lists 里，恒回 U32(0)，
				// 等于告诉客户端「你没有任何任务状态」。客户端据此认为所有任务
				// 都是全新的，一次性任务重登后就能再接、再完成一次。
				// 现在按 tbluserquest 回真列表，格式由 friendopt.ini 的
				// queststate 决定（v1/v2/v3/off），详见 QuestStateBody 上方注释。
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_NEW_QUEST_STATE_OK)
					.Bytes(QuestStateBody(session)).Payload());
				// ★ v72 -- 362 之后必须补 374。362 的批量应用函数 0x5CB530 会先
				//   map.find(manager+4) 查前置记录，登录瞬间那张表是空的，整份
				//   列表会被一条条跳过（"No NewQuest!!!"）。374 单条推送走
				//   0x5C6C00 的 find-or-insert，不需要前置记录，能真正建表。
				//   没有这一步，NPC 头上那个「!」永远不会消失。
				List<byte[]> sync = QuestStateSyncPackets(session);
				for (int i = 0; i < sync.Count; i++)
				{
					Send(stream, link, sync[i]);
				}
				// ★ v74 -- 374 建完状态之后，再补「進行中」任务的条件进度。
				//   顺序同样不能反：366 会查 manager+0x54[questNum]，
				//   状态没建出来时它什么都不做。
				List<byte[]> prog361 = QuestProgressAtLogin(session);
				for (int i = 0; i < prog361.Count; i++)
				{
					Send(stream, link, prog361[i]);
				}
				return;
			}
			// ★ v74 -- 364 在客户端是 recv 侧
			//   "onRecvGetNewQuestAccumulablePointOK Size=[%d]"（整表下发）。
			//   正常客户端不会主动发 364，这里只是防御性兜底：真收到了就回
			//   一个「0 条」的 364（等价于「没有任何条件进度」），
			//   不要去动客户端已有的进度表（364 会先清空再重填）。
			if (op == (int)TlAgentPacket.GET_NEW_QUEST_ACCUMULABLE_POINT_OK)
			{
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_NEW_QUEST_ACCUMULABLE_POINT_OK)
					.U32(0).Payload());
				return;
			}
			if (op == (int)TlAgentPacket.MY_FARM_COLLECTION_LIST_REQ)
			{
				// v32: the TalesBook / farm collection. Was falling into
				// EmptyU32Lists below, which answered "0 collected entries"
				// and left the book blank.
				Send(stream, link, new TlWriter((int)TlAgentPacket.MY_FARM_COLLECTION_LIST_OK)
					.Bytes(FarmCollectionBody()).Payload());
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
			if (op == (int)TlAgentPacket.GET_MY_TICKET_INFO_REQ)
			{
				// "Give every player a farm ticket, and make it never expire."
				// This used to answer 0 / 0, which is "no ticket", so any UI that
				// gates on it fell through to the buy-ticket branch and loaded
				// gui\farm\FarmTicketBuy.gui - a file this build does not ship.
				// Answering a large count plus a far deadline keeps the ticket
				// permanent without touching the item table.
				// friendopt.ini:  farmticket=<count>  (default 999, 0 = old behaviour)
				int tickets;
				if (!int.TryParse(FriendOpt("farmticket", "999"), out tickets))
				{
					tickets = 999;
				}
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_MY_TICKET_INFO_ACK)
					.U32(0).U32((uint)Math.Max(0, tickets)).Payload());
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
				// v70 -- 这个 handler 以前是空壳：读个 u32 就回 371，什么都不记。
				// 后果就是「接过的任务、做过的任务」在服务端没有任何痕迹，
				// 客户端一重登，361/362 拿回空列表，所有任务又变回可接。
				//
				// 370 的真实载荷（抓包实测 20 字节）：
				//   +0x00 u32 questNum      1 / 115  ← essennewquest.fdQuestNum
				//   +0x04 u32 0
				//   +0x08 u32 1             条件个数
				//   +0x0C u32 106 / 338     条件号
				//   +0x10 u32 53 / 63       条件计数
				// 以前只读第一个 u32（这个是对的），后面三个纯粹丢掉了。
				int quest = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				int condNum = 0;
				int condCount = 0;
				if (reader.Remaining >= 8)
				{
					reader.U32();
					condNum = (int)reader.U32();
					condCount = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				}

				// questaccept=progress（默认）-> 接取记 fdState=0（進行中），
				//                            完成由 379 那条链路记 fdState=1；
				// questaccept=done          -> 接取即记 fdState=1。
				//
				// ★ 为什么默认 progress：14:28~14:32 的日志证明客户端**会**发
				//   379(COMPLETE_NEW_QUEST_REQ)（complete quest 100/5/101/3004/8
				//   全部落库了），所以「接取」和「完成」是两个独立事件，
				//   不该在接取时就写成已完成，否则任务书里会立刻显示「完了」。
				string acceptMode = FriendOpt("questaccept", "progress").ToLowerInvariant();
				int state = acceptMode == "done" ? 1 : 0;
				int acct = session.AccountId ?? 0;

				// v71 -- 拒绝式重复接取（opcode 已按客户端反汇编改正）。
				//
				// 15:04 的判定实验证明了：客户端**不看** 362 的状态列表来决定
				// 给不给任务（我们把 essennewquest 全部 153 个任务都报成已完成，
				// NPC 照样把任务 1 摆出来、客户端照样发 370）。
				// 真正的闸门是「服务端拒绝 + 原因码」，客户端 0x59C8E0 那张
				// 0..10 的文案表就是给这条路径用的：
				//   1 CANT_START  2 CANT_GIVEUP  3 DIDNT_START
				//   4 INVALID_QUEST_NUMBER  5 INVALID_CONDITION_NUMBER
				//   6 NOT_EQUAL_SERVER_VALUE  7 I_AM_NOT_IN_GAME_ROOM
				//   8 NOT_ENOUGH_CONDITION  9 NOT_EXIST_CHALLENGE_MISSION
				//  10 ALREADY_STARTED
				//
				// ★ v71 关键修正：这两个 opcode 以前用反了。
				//   371 = 失败（原因码 + 任务号，2 个 u32）   <- 0x5C5DD0 的 switch
				//   372 = 成功（任务号，1 个 u32）             <- onRecvStartNewQuestOK
				//   以前「成功」回 371，等于每次接取都告诉客户端「失败，原因=任务号」；
				//   而「拒绝」回 372，等于告诉客户端「这个任务接上了」，
				//   于是它把号（我们的原因码 10）当成任务号记成受注中。
				//
				// friendopt.ini:
				//   questrefuse=ab (默认) 载荷 [原因][任务号]
				//   questrefuse=ba        载荷 [任务号][原因]
				//   questrefuse=a         载荷 [原因]
				//   questrefuse=off       不拒绝，一律回成功
				//   questrefuse=all       连 fdState=0（進行中）也拒绝（默认只拒已完成）
				// ★ v72 -- 默认值改成 resume：不再「拒绝」，而是「补一条状态」。
				//
				// 用户实测诉求是「接过/做过的任务不要再摆出来，NPC 别挂 !」。
				// 单纯回 371 拒绝只挡得住那一次点击，客户端状态表仍是空的，
				// 「!」照旧挂着；而且 371 的 reason=10 还会弹一条提示。
				//
				// 正确做法是趁这次 370 把状态写进客户端：
				//   372 START_NEW_QUEST_OK         -> 满足请求 + 建记录（state=2）
				//   374 CHANGE_NEW_QUEST_STATE_OK  -> 立刻改成真状态（4 完了 / 1 受注中）
				// 374 走 0x5C6C00 的 find-or-insert，不受 362 那道 map.find 闸门限制，
				// 所以这一次能把记录真正建起来，之后 NPC 就不再摆它了。
				string refuseMode = FriendOpt("questrefuse", "resume").ToLowerInvariant();
				int reason = 10;
				int known = -1;
				if (quest > 0 && refuseMode != "off")
				{
					try
					{
						known = db.QuestStateOf(acct, quest);
					}
					catch (Exception ex)
					{
						TlLog.Warn("quest known check failed: " + ex.Message);
					}
				}
				// v71 -- 登录宽限：客户端在 362 之后 0.15 秒会自己发 370
				// （司書のガイド 1/5 的自动重连，人不可能点这么快）。
				int graceSec = 0;
				int.TryParse(FriendOpt("questrefusegrace", "10"), out graceSec);
				bool inGrace = graceSec > 0
					&& session.OpenedAtUtc != default(DateTime)
					&& (DateTime.UtcNow - session.OpenedAtUtc).TotalSeconds < graceSec;

				// ★ v73 -- 登录瞬间那条「自动开始」不能落库，必须复位成未受注。
				//
				// 现象（用户实测）：1 级新账号（userinfogame.fdExp=0）进公园，
				//   **全部 NPC 头上没有「!」，对话里也没有可接项**。
				// 原因：1 级角色唯一能接的就是新手引导「司書のガイド 1」(quest 1)，
				//   而客户端在登录后 0.1 秒会自己发一条 370 把它接掉
				//   （日志 `start quest 1 cond=1x106 -> ... (saved)`），
				//   我们照单落库 → 客户端把它标成受注中 → 连司書的「!」也没了。
				//
				// 依据（反汇编）：checkOpenNewQuest 0x5CCD20 第一件事就是
				//     lea ecx,[ebp+4]
				//     call 0x5BD6A0        ; 查客户端任务记录表
				//   「!」完全由这张表决定，state != 0 就不摆出来。
				//
				// 处理：宽限窗口内、库里没记录的任务，第一次 370 只做
				//   372          满足请求（不回客户端会卡在等待）
				//   374(quest,0) 立刻复位成「未受注」（wire 0），把「!」还回去
				// 不落库。玩家真的点「接取」时的第二次 370 才走正常落库，
				// 于是「能接一次 → 完成后不再接」这条链路就成立了。
				//
				// friendopt.ini:
				//   questautoreset=1  (默认) 开
				//   questautoreset=0  关（退回 v72 行为：自动开始直接落库）
				string autoReset = FriendOpt("questautoreset", "1").Trim().ToLowerInvariant();
				if (autoReset != "0" && autoReset != "off" && autoReset != "false"
					&& inGrace && known < 0 && quest > 0)
				{
					if (session.AutoResumeReset == null)
					{
						session.AutoResumeReset = new HashSet<int>();
					}
					if (session.AutoResumeReset.Add(quest))
					{
						Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK)
							.U32((uint)quest).Payload());
						byte[] reset = QuestStateOne(quest, 0);
						if (reset != null)
						{
							Send(stream, link, reset);
						}
						TlLog.Info("start quest " + quest + " auto-start at login -> 372 + 374(0) reset (not saved)");
						return;
					}
				}

				if ((refuseMode == "resume" || refuseMode == "r") && known >= 0)
				{
					int wire = known >= 1 ? 4 : 1;
					Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK)
						.U32((uint)quest).Payload());
					byte[] one = QuestStateOne(quest, wire);
					if (one != null)
					{
						Send(stream, link, one);
					}
					TlLog.Info("start quest " + quest + " -> resume 372+374 state=" + wire
						+ " (db=" + known + ", no db write)");
					return;
				}
				bool refuseAll = refuseMode == "all";
				bool refuseDone = refuseMode != "off" && (refuseAll ? known >= 0 : known >= 1);
				if (refuseDone && inGrace)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK).U32((uint)quest).Payload());
					Send(stream, link, new TlWriter((int)TlAgentPacket.GET_NEW_QUEST_STATE_OK)
						.Bytes(QuestStateBody(session)).Payload());
					TlLog.Info("start quest " + quest + " auto-resume in grace -> 372 OK + 362 repush (no db write)");
					return;
				}
				if (refuseDone)
				{
					TlWriter fail = new TlWriter((int)TlAgentPacket.START_NEW_QUEST_FAILED);
					if (refuseMode == "ba")
					{
						fail.U32((uint)quest).U32((uint)reason);
					}
					else if (refuseMode == "a")
					{
						fail.U32((uint)reason);
					}
					else
					{
						fail.U32((uint)reason).U32((uint)quest);
					}
					Send(stream, link, fail.Payload());
					TlLog.Info("start quest " + quest + " REFUSED (already known, state=" + known
						+ ") -> 371 FAILED payload=" + refuseMode + " reason=" + reason);
					return;
				}

				bool saved = false;
				if (quest > 0)
				{
					try
					{
						saved = db.AcceptQuest(acct, quest, state);
					}
					catch (Exception ex)
					{
						TlLog.Warn("quest accept save failed user=" + acct + " quest=" + quest + ": " + ex.Message);
					}
				}
				TlLog.Info("start quest " + quest + " cond=" + condNum + "x" + condCount
					+ " -> mode=" + acceptMode + " state=" + state + (saved ? " (saved)" : " (unchanged)"));

				// ★ v74 -- 接取成功后的完整回包序列。
				//
				//   372 START_NEW_QUEST_OK        -> 0x5CE460，只做 setNewQuestState(questNum,2)
				//   368 START_NEW_QUEST_OK_368    -> 0x5CBAD0，setNewQuestState(2)
				//                                    + 0x5C4300 清开放点
				//                                    + NPC 台词播报 + UI 刷新
				//   366 条件进度（每个条件一条）  -> 0x5CDA00，写 manager+0x60[condNum]=point，
				//                                    然后跑 checkOpenNewQuest /
				//                                    checkCompleteNewQuest，
				//                                    达成后客户端自己发 379。
				//
				//   顺序不能反：366 的处理函数会去查 manager+0x54[questNum] 的 state，
				//   表里没记录时会走 "None Type NewQuest!!!" 分支什么都不做。
				//   所以必须先 372（或 368）把 state 建出来，再推 366。
				//
				//   friendopt.ini:
				//     queststart368=1   (默认) 额外补一个 368，让 NPC 台词和 UI 一起刷新
				//     queststart368=0   只发 372（v73 行为）
				Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK).U32((uint)quest).Payload());
				string start368 = FriendOpt("queststart368", "1").Trim().ToLowerInvariant();
				if (start368 != "0" && start368 != "off" && start368 != "false")
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.START_NEW_QUEST_OK_368)
						.U32((uint)quest).Payload());
				}
				string openMode = FriendOpt("questpointopen", "0").Trim().ToLowerInvariant();
				bool includeOpen = openMode == "1" || openMode == "on" || openMode == "true";
				List<byte[]> prog = QuestProgressPackets(quest, includeOpen);
				for (int i = 0; i < prog.Count; i++)
				{
					Send(stream, link, prog[i]);
				}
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
				TlLog.Info("quest condition " + quest);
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
					TlLog.Info("shop buy item " + ticket + " -> " + granted + " days=" + days + " tr=" + money + " cash=" + cash);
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
				// v71 -- 260 = 客户端「我拿到这个东西了，给我记录」。
				// 抓包里 10/10 次都紧跟 370(接取) 成功之后，物品是任务奖励
				// （1900 豆 / 1904 イチゴ / 2315 材料ふろしき / 2319 ドレス）。
				// 以前只回 261 不落库 -> 重登后奖励消失（我的房间空了）。
				// questitem=grant（默认）落库；=off 退回旧行为（只回记录）。
				int item = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				TlCatalogueItem desc = db.FindItem(item);
				int shown = desc != null && desc.GrantItemNum > 0 ? desc.GrantItemNum : item;
				TlCatalogueItem wear = db.FindItem(shown) ?? desc;
				int days = desc != null && desc.LeaseDays > 0 ? desc.LeaseDays : StarterLeaseDays;
				string itemMode = FriendOpt("questitem", "grant").ToLowerInvariant();
				bool granted = false;
				int acct = session.AccountId ?? 0;
				if (itemMode != "off" && itemMode != "0" && acct > 0 && shown > 0)
				{
					try
					{
						granted = db.GrantItem(acct, shown, wear != null ? wear.FdCharacter : 0, days);
					}
					catch (Exception ex)
					{
						TlLog.Warn("item grant save failed item=" + shown + ": " + ex.Message);
					}
				}
				Send(stream, link, ItemRecord(261, wear, shown, ItemDeadline(session, days), false));
				TlLog.Info("item record " + item + " -> " + shown
					+ (granted ? " (granted, saved)" : " (record only)"));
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
					TlLog.Info("alchemist mix " + requested + " -> " + mix.ItemNum + " attrs " + mix.Attrs.Count);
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
				// 格式：U32 count + count × 24 字节（见 QuestInfoBody 的注释）。
				Send(stream, link, new TlWriter((int)TlAgentPacket.GET_QUEST_INFO_EX_OK)
					.Bytes(QuestInfoBody(session)).Payload());

				// v71b -- 344 之后再补一条 362。
				// 客户端 0x5CB530 应用 362 时，先 `map.find(questNum)` 查 this+4，
				// 查不到就打 "No NewQuest!!!" 跳过；而 this+4 是 344 灌进去的。
				// 登录时 361(362) 比 343(344) 早十几秒到，那时候表还是空的，
				// 整份状态被丢光 —— 这就是「362 回了也没用」的真因。
				// 这里在 344 之后立刻再推一次，此时表已经有货了。
				string push = FriendOpt("queststatepush", "1").Trim().ToLowerInvariant();
				if (push != "0" && push != "off" && push != "false")
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.GET_NEW_QUEST_STATE_OK)
						.Bytes(QuestStateBody(session)).Payload());
					TlLog.Info("quest state repush after 344");
				}

				// ★ v72 -- 374 状态批次：本条连接补推一次。
				//   361 那一刻客户端可能还没建好任务管理器，这里（登录后约
				//   十秒、已经进到游戏里）再补一遍，确保状态真的写进去了。
				//   374 是 find-or-insert（0x5C6C00），不依赖 344/362 灌表，
				//   所以这是「NPC 头上感叹号」唯一可靠的关掉方式。
				if (!session.QuestState374Sent)
				{
					session.QuestState374Sent = true;
					List<byte[]> sync344 = QuestStateSyncPackets(session);
					for (int i = 0; i < sync344.Count; i++)
					{
						Send(stream, link, sync344[i]);
					}
					// ★ v74 -- 状态建好之后再补「進行中」任务的条件进度。
					List<byte[]> prog344 = QuestProgressAtLogin(session);
					for (int i = 0; i < prog344.Count; i++)
					{
						Send(stream, link, prog344[i]);
					}
				}

				// FROZEN v47 -- 344 之后补发「接取 + 完成」。
				//
				// ★ 为什么必须服务端主动推：
				//   客户端根本没有「主动上报任务完成」的路径。全 exe 里
				//   push 0x17B(379) 只有 0x59EE5B 一处，而 0x59EE10 这个
				//   分派函数地址在整个 .text/.rdata 里零引用（死代码）。
				//   客户端侧 379 永远不会发出来，所以只能服务端替它判定。
				//
				// ★ 为什么数据库里没有进度：
				//   userinfogame 只有 fdExp/fdGameMoney/fdLadderPoint/
				//   fdAvatarCharacterSettingNum/fdLikeable 五列，全库
				//   show tables 里也只有 essennewquest* 这些静态配置表，
				//   没有任何 user quest 进度表 —— 这正是「每次登录任务 100
				//   都变成可接状态」的根因。
				//
				// ★ 顺序：先 371(START_NEW_QUEST_OK) 再 380(COMPLETE_NEW_QUEST_OK)。
				//   客户端的 380 handler 是 [任务管理器]->vtable[0x1FC](questNum)，
				//   它会刷新任务管理器并重画右上角书图标。
				//
				// FROZEN v54 -- 任务号固定 100，不再从 friendopt.ini 读。
				// 详见 BookQuestNum 常量处的说明。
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
						// v72b -- 380 换成 376。380 在客户端是 0x59CA00，一个读
						// 五个栈参数的函数，拿 4 字节载荷喂它会把任务管理器写坏，
						// 表现就是「新账号第一次登录之后接不了任何任务」。
						Send(stream, link, new TlWriter(CompleteQuestOpcode()).U32((uint)bookQuest).Payload());
						CompleteQuestOf(acct, bookQuest);
						TlLog.Info("quest book accept+complete " + bookQuest + " (first time, popup once, complete op="
							+ CompleteQuestOpcode() + ")");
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
				// FROZEN v46 / v53 -- 完成的任务必须落库（tbluserquest）。
				// 客户端回包只带 quest id，服务端不记的话，下一次 344
				// 刷新就把它当成没做过 —— 这就是童话书「亮一下就灭」的原因。
				CompleteQuestOf(session.AccountId ?? 0, quest);
				// v72b -- 同上：376 才是 onRecvCompleteNewQuestOK，380 不是。
				Send(stream, link, new TlWriter(CompleteQuestOpcode()).U32(quest).Payload());
				TlLog.Info("complete quest " + quest + " (op=" + CompleteQuestOpcode() + ")");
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
				TlGift gift = db.FindGift(session.AccountId ?? 0, giftId);
				if (gift == null)
				{
					Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_ACCEPT_GIFT_ACK).U32(1).Payload());
					TlLog.Info("gift accept " + giftId + " -> missing");
					return;
				}
				int stored = db.Grant(session.AccountId.Value, gift.ItemNum);
				db.DeleteGift(session.AccountId.Value, gift.Id);
				Send(stream, link, new TlWriter((int)TlAgentPacket.SHOP_ACCEPT_GIFT_ACK).U32(0).U32((uint)stored).Payload());
				TlCatalogueItem wear = db.FindItem(stored);
				TlCharacter wearer = Current(db, session);
				int closet = wear != null && wear.FdCharacter != 0 ? wear.FdCharacter : (wearer != null ? wearer.ModelId : 0);
				int days = wear != null && wear.LeaseDays > 0 ? wear.LeaseDays : StarterLeaseDays;
				Send(stream, link, ItemRecord(261, wear, stored, ItemDeadline(session, days), false, closet));
				TlLog.Info("gift accept " + gift.Id + " item " + gift.ItemNum + " -> " + stored);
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
				// MSG_CREATE_FARM_OK - 「ファームを作成するのに成功しました。」.
				// That is the popup that showed up on every single farm entry, so
				// silent is the default now. The struct is still filled either
				// way; only the notification is suppressed.
				// friendopt.ini:  farmjoinpopup=0 (default, silent, no box)
				//                 farmjoinpopup=1 (old behaviour, box every entry)
				bool joinPopup = FriendOpt("farmjoinpopup", "0") == "1";
				Send(stream, link, FarmInfo(wantFarm, farmTitle, !joinPopup));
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
				// Both tabs get the row: mode 1 renders it straight into the
				// chat list (0x7FB7F0 -> 0x807C30), while mode 0 hands it to
				// vtable+0x3B0 with arg 0, which returns immediately, but the
				// merge loop at 0x95006E still copies row+0x24 -> entry+0x44
				// (map image) and row+0x34 -> entry+0x9C (capacity) into the
				// client's own my-farm entry. The row is therefore harmless on
				// tab 0 and useful.
				if (selfFarm > 0 && FarmTalkingOf(selfFarm))
				{
					Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_16, FarmListRow(selfFarm, db, session, listTab)));
					TlLog.Info("farm list poll " + farmOp + " tab=" + listTab + " farm=" + selfFarm + " -> 1 row");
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
				// the item description in the first slot. friendopt.ini:
				//   farmplace=1 (default) answer op 30
				//   farmplace=0 stay silent (pre-v36 behaviour)
				int placeCount = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				List<int> placeIds = new List<int>();
				for (int i = 0; i < placeCount && reader.Remaining >= 4; i++)
				{
					placeIds.Add((int)reader.U32());
				}
				if (FriendOpt("farmplace", "1") == "0")
				{
					TlLog.Info("farm place " + placeIds.Count + " item(s) ignored (farmplace=0)");
					return;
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
				return;
			}
			if (farmOp == (int)TlFarmPacket.FARM_GET_FARM_MAP_INFO_REQ)
			{
				Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_38, TlWriter.Bare(8).U32(0).Payload()));
				Send(stream, link, FarmWrap((int)TlFarmPacket.FARM_GET_FARM_MAP_INFO_FAILED, TlWriter.Bare(16).U32(0).U32(farmId).U32(FarmMapType).Payload()));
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
				int id = reader.Remaining >= 4 ? (int)reader.U32() : 0;
				// Case 0x23 reads nothing and clears the map-object buffer.
				Send(stream, link, FarmWrap((int)TlFarmPacket.UNK_35, new byte[0]));
				TlLog.Info("farm clear map " + id);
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
				TlWriter card = TlWriter.Bare(320);
				card.U32(who != null ? 0 : 1);
				card.Bytes(UserInfoBody(db, session, whoNick));
				byte[] cardBytes = card.Payload();

				// The client's own farm enum (TlOpcodes.Generated.cs in the HK
				// tree) names 101 GET_USER_INFO, and the 101 reader at 0x952740
				// walks exactly the same wire fields as the 111 reader at
				// 0x95515C, so the body above is correct for both.
				//
				// Yet the farm master window still rendered the wrong card while
				// the very same body sent as 111 (click a friend -> profile)
				// rendered correctly. The 101 reader targets a different C++
				// class: every member lands 4 bytes further in than 111's does
				// (level +0x74 vs +0x70, look +0x7C vs +0x78, game block +0xA4
				// vs +0xA0 ...), and it never reads the trailing profile block.
				// That class is not the one the master window paints from.
				//
				// So also answer with a plain 111, which is the packet the
				// working profile card already uses. friendopt.ini:
				//   farmcard=both (default) | 101 | 111
				string cardMode = FriendOpt("farmcard", "both");
				if (cardMode == "101" || cardMode == "both")
				{
					Send(stream, link, FarmWrap(101, cardBytes));
				}
				if (cardMode == "111" || cardMode == "both")
				{
					Send(stream, link, UserInfo(db, session, whoNick));
				}
				TlLog.Info("farm user card req=" + wantNum + " -> '" + whoNick
					+ "' id=" + (who != null ? who.Id : 0) + " mode=" + cardMode
					+ " len=" + cardBytes.Length
					+ " hex=" + HexOf(cardBytes, 0, 120));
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
				TlLog.Info("farm talking mode farm=" + talkFarm + " talking=" + talkingFlag
					+ " type=" + typeByte + " maxByte=" + maxByte + " tail=" + tailByte
					+ " -> max=" + talkMax + " public=" + (FarmPublicOf(talkFarm) ? 1 : 0)
					+ " title='" + talkTitle + "'");
				return;
			}
			TlLog.Info("unhandled farm opcode " + farmOp + " bytes=" + reader.Remaining + " hex=" + Hex(reader));
		}

		// ==================================================================
		// v69 -- 角色本体表缓存（itemDescNum -> fdCharacter）。
		//
		// 「我的房间 → キャラクター」以前按 fdCharacter 201..205 硬编码过滤，
		// 只认韩版 5 个角色；日版主线的 fdCharacter 是 1..15，于是
		// ヴェラ(15)/ハル(14)/アベル(13)/クロ(12)/ユキ(11) 买完不显示，
		// 连开号自带的光光(駿, fdCharacter=1) 也一起消失。
		//
		// 正确判据是「这个 itemDescNum 在 tblavataritemdesc 里是不是
		// fdItemCategory=1001」，即角色本体（服装部件的 category 是 2001..2004）。
		// 见 TlDb.CharacterBodies 上方注释。
		// ==================================================================
		private static Dictionary<int, int> _characterBodies;
		private static readonly object CharacterBodiesLock = new object();

		private static void EnsureCharacterBodies()
		{
			if (_characterBodies != null || Database == null)
			{
				return;
			}
			lock (CharacterBodiesLock)
			{
				if (_characterBodies != null)
				{
					return;
				}
				Dictionary<int, int> map = Database.CharacterBodies();
				_characterBodies = map;
				TlLog.Info("character bodies rows=" + map.Count);
			}
		}

		private static void HandleMyRoom(NetworkStream stream, TlLink link, TlDb db, Session session, string remote, TlReader reader)
		{
			int kind = reader.Remaining > 0 ? reader.U8() : -1;
			TlCharacter me = Current(db, session);
			if (kind == (int)TlMyRoomPacket.GET_CHARACTER_LIST_REQ)
			{
				// v27: this reply is the last thing the client receives before it
				// dies on the park-clown -> my farm path:
				//   17:02:45 lobby  leave room -> myroom kind 0 -> room gear items
				//                   -> enter channel            (fine)
				//   17:03:08 farm   myroom kind 0 -> nothing, socket closed
				// No "leave room" precedes the farm one, so the client rebuilds
				// its avatar while still inside the lobby channel -- a different
				// code path from the normal one. The list contents are therefore
				// the only variable left, and they are selectable:
				//
				//   all   = [BaseModelId] + 201..205 item ids   (current default)
				//   base  = [BaseModelId] only
				//   model = [ModelId] only   <- the model actually being worn
				//
				// BaseModelId is the character SLOT number (1 here) while
				// ModelId is the real avatar model (202). If the client feeds
				// this list straight into the model loader, a slot number there
				// is garbage.
				string charMode = FriendOpt("charlist", "all");
				EnsureCharacterBodies();
				List<int> nums = new List<int>();
				if (charMode == "model")
				{
					if (me != null && me.ModelId > 0)
					{
						nums.Add(me.ModelId);
					}
				}
				else if (me != null)
				{
					if (charMode == "base")
					{
						if (me.BaseModelId > 0)
						{
							nums.Add(me.BaseModelId);
						}
					}
					else
					{
						// v69 -- 按「角色本体」判定，不再按 fdCharacter 范围。
						// 之前这里写的是 it.FdCharacter 在 201..205 才收，
						// 于是 fdCharacter 1..15 的日版角色全被吞掉：
						//   光光(駿)=1、ユキ=11、クロ=12、アベル=13、ハル=14、ヴェラ=15
						// 而库里这 6 个角色明明都有本体记录。
						// 判据换成「itemDescNum 是不是 tblavataritemdesc 里
						// fdItemCategory=1001 的条目」，服装部件(2001..2004)自然被排除。
						// 按 ItemNum 升序保证每次登录顺序一致。
						List<TlItem> owned = new List<TlItem>(me.Items);
						owned.Sort(delegate(TlItem a, TlItem b) { return a.ItemNum.CompareTo(b.ItemNum); });
						foreach (TlItem it in owned)
						{
							int ch;
							if (_characterBodies != null && _characterBodies.TryGetValue(it.ItemNum, out ch)
								&& ch > 0 && !nums.Contains(ch))
							{
								nums.Add(ch);
							}
						}
						// 兜底：一个本体记录都没有的账号，至少把当前模型发出去，
						// 免得列表彻底空白、连「装着」按钮都点不了。
						if (nums.Count == 0 && me.BaseModelId > 0)
						{
							nums.Add(me.BaseModelId);
						}
					}
				}
				TlWriter body = TlWriter.Bare(2 + nums.Count * 2).U8(nums.Count);
				foreach (int n in nums)
				{
					body.U16(n);
				}
				Send(stream, link, MyRoomAck((int)TlMyRoomPacket.GET_CHARACTER_LIST_ACK, body.Payload()));
				TlLog.Info("myroom kind 0 mode=" + charMode
					+ " base=" + (me != null ? me.BaseModelId : -1)
					+ " model=" + (me != null ? me.ModelId : -1)
					+ " -> character list " + string.Join(",", nums.ConvertAll(n => n.ToString()).ToArray()));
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
				AddFriendOf(me, target);
				AddFriendOf(other.AccountId, myNick);
				// ---- ADD_FRIEND_ACK (sub 3) ----------------------------------
				// The requester's client only pops "已送出好友邀請" and only
				// puts the row into the 等待確認 list when it receives sub 3.
				// Verified against the reference implementation
				// (TalesRunner-HK-2013 AddFriendSuccess.cs):
				//   STR nick | u32 0 | i16 group | u64 0
				// and against this client's handler at 0x9499CD:
				//   0x9499EF 0x919560 STR -> nick
				//   0x9499FF vtbl+0xC u32
				//   0x949A0D vtbl+0xC u16
				//   0x949A18 0x91A8A0(conn+0x40, &nick)   ; pending set insert
				//   0x949A80 rec+0xCD = 0
				//   0x949A8E rec+0xCC = 0                 ; not blocked
				//   0x949AA0 rec+0xC8 = <u32>             ; status
				// The previous build answered with sub 6, which the client
				// treats as a settled roster row - no toast, no pending row.
				TlWriter addAck = TlWriter.Bare(64);
				addAck.Ansi(target).U32(0).U16((ushort)(group & 0xFFFF)).U64(0);
				Send(stream, link, Community(3, addAck.Payload(), wide));
				// The target still needs a settled roster row, otherwise the
				// new friend only shows up after their next login.
				PushToUser(other.AccountId, Community(6, FriendEntry(myNick, 0, FriendGroup()), false));
				TlLog.Info("community add friend '" + target + "' mutual with usernum "
					+ other.AccountId + " msg='" + message + "'");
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
				int me = session.AccountId ?? 0;
				List<string> inGroup = FriendsOf(me);
				// sub 6 alone did not put anything under the group node (log:
				// sub=10 rem=12 hex=07 "Friends" 00 -> "1 sub6 rows" and the
				// 友達 tab still drew nothing). sub 6 only fills the roster
				// cache at edi+0xA330; what a tab actually paints is the list
				// vector at edi+0xA35C, and the only opcode that fills it is
				// sub 39 (0x94AB17, mode 0 = clear then push_back one 0x24 byte
				// row per entry). So answer the group query with a sub 39 too.
				//
				// friendopt.ini:  grouplist=39|6|11|both
				//   39   - sub 39 mode 0 list only (default)
				//   6    - sub 6 roster rows only (previous behaviour)
				//   11   - sub 11 rows only
				//   both - sub 6 roster rows and then the sub 39 list
				string how = FriendOpt("grouplist", "6");
				if (how == "6" || how == "both" || how == "11")
				{
					foreach (string nick in inGroup)
					{
						if (how == "11")
						{
							TlWriter row = TlWriter.Bare(48);
							row.Ansi(nick).U32(0).U8(FriendGroup() & 0xFF);
							Send(stream, link, Community(11, row.Payload(), wide));
						}
						else
						{
							Send(stream, link, Community(6, FriendEntry(nick, 0, FriendGroup()), wide));
						}
					}
				}
				if (how == "39" || how == "both")
				{
					TlWriter l = TlWriter.Bare(256);
					l.U8(0);                            // mode 0 = whole list
					l.U32(inGroup.Count);
					foreach (string nick in inGroup)
					{
						l.U16((ushort)(FriendGroup() & 0xFFFF));
						l.U8(0);                        // 0 = normal row
						l.Ansi(nick);
					}
					Send(stream, link, Community(39, l.Payload(), wide));
				}
				TlLog.Info("community group '" + group + "' -> " + inGroup.Count
					+ " rows via " + how);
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
						// Accept: both sides gain each other, and the other
						// client gets the roster entry pushed right away.
						RemovePendingOf(me, target);
						AddFriendOf(me, target);
						if (otherNum > 0 && myNick.Length > 0)
						{
							AddFriendOf(otherNum, myNick);
						}
					}
					else if (sub == 11)
					{
						RemovePendingOf(me, target);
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
						PushToUser(otherNum, Community(6, FriendEntry(myNick, 0, FriendGroup()), false));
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
				// GET_REQUESTED_TO_ME_REQ -> 30 carries exactly one requester
				// nickname and the client pops "X さんが友達申請をしました" from
				// it. Friendship is made mutual at add time, so there is never
				// anything pending: stay silent. Sending a name here is what
				// kept re-opening the dialog on every login.
				List<string> pending = PendingOf(session.AccountId ?? 0);
				TlLog.Info("community requested-to-me " + pending.Count + " (none reported)");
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
				// friendopt.ini:
				//   listrows = empty (default) | friend | all
				//     empty  - nothing anywhere (遮断 looks clean)
				//     friend - roster into modes 1..3, 遮断 stays empty
				//     all    - roster into every mode, 遮断 included (experiment)
				//   rowgroup = the u16 key written into each row (tree parent /
				//              depth). 0 renders at the top level; 1 nests under
				//              the node sub 32 created.
				//   rowflag  = the bool written into each row.
				string opt = FriendOpt("listrows", "empty");
				bool wantRows = opt == "all" || (opt == "friend" && mode != 0);
				// When the player expands a node the client echoes the node back:
				//   u8 mode | u16 key | u8 flag | STR name
				// live log: sub=38 rem=13 hex=02-00-00-01-05-00-00-00 "test2"
				// i.e. mode=2, key=0, flag=1, name="test2". That key is the id the
				// client itself assigned to the node, so answering with it is far
				// better than guessing a constant in friendopt.ini.
				int echoKey = -1;
				string echoName = "";
				if (reader.Remaining >= 3)
				{
					echoKey = reader.U16();
					if (reader.Remaining >= 1)
					{
						reader.U8();                      // flag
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
				int rowGroup = echoKey >= 0 ? echoKey : FriendRowGroup();
				int rowFlag = FriendRowFlag();
				List<string> rows = FriendsOf(session.AccountId ?? 0);
				if (echoKey >= 0)
				{
					TlLog.Info("community list mode " + mode + " echo key=" + echoKey
						+ " flag=" + rowFlag + " name='" + echoName + "'");
				}
				if (wantRows && mode == 0)
				{
					// mode 0 is the only branch that consumes `count` rows.
					TlWriter bulk = TlWriter.Bare(256);
					bulk.U8(0).U32(rows.Count);
					foreach (string nick in rows)
					{
						bulk.U16((ushort)(rowGroup & 0xFFFF));
						bulk.U8(rowFlag & 0xFF);
						bulk.Ansi(nick);
					}
					Send(stream, link, Community(39, bulk.Payload(), wide));
					TlLog.Info("community list mode 0 -> " + rows.Count
						+ " rows key=" + rowGroup + " flag=" + rowFlag);
					return;
				}
				if (wantRows && rows.Count > 0)
				{
					// modes 1..3 read exactly one row per packet, so replay one
					// packet per friend; the client dedupes with 0x931A10.
					//
					// rowgroup=auto replays the same friend once per candidate
					// key (0..3) so a single click tells us which key nests the
					// row under the sub 32 node and which one leaves it at the
					// top level.
					string keySpec = FriendOpt("rowgroup", "");
					int[] keys = keySpec == "auto"
						? new int[] { 0, 1, 2, 3 }
						: new int[] { FriendRowGroup() };
					foreach (int key in keys)
					{
						foreach (string nick in rows)
						{
							TlWriter one = TlWriter.Bare(128);
							one.U8(mode).U32(1)
							   .U16((ushort)(key & 0xFFFF))
							   .U8(rowFlag & 0xFF)
							   .Ansi(nick);
							Send(stream, link, Community(39, one.Payload(), wide));
						}
					}
					TlLog.Info("community list mode " + mode + " -> " + rows.Count
						+ " rows keys=" + string.Join(",", keys) + " flag=" + rowFlag);
					return;
				}
				// listrows=empty -> a clean, empty list for every mode.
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
				// The client sends 45 and 47 as *requests* with an empty body
				// (the reference enum labels them as ACKs, so its numbering is
				// off by one here). The previous build answered them with 46
				// and 48 and the friend window stayed healthy, so keep that.
				Send(stream, link, Community(46, TlWriter.Bare(16).Ansi(" ").Payload(), wide));
				return;
			}

			if (sub == 47)
			{
				Send(stream, link, Community(48, TlWriter.Bare(8).U32(0).Payload(), wide));
				return;
			}

			if (sub == 46)
			{
				Send(stream, link, Community(47, TlWriter.Bare(8).U8(0).I32(0).Payload(), wide));
				return;
			}

			TlLog.Info("community sub " + sub + " unhandled bytes=" + reader.Remaining
				+ " hex=" + reader.PeekHex(48));
		}

		/// <summary>
		/// Runtime-tunable friend-window knobs, read straight out of
		/// friendopt.ini on every use so a value can be changed and the window
		/// reopened without restarting the server.
		///
		///   group=0        group index stamped on every roster row
		///   gname1=        first string of the sub 32 group row (arg2)
		///   gname2=Friends second string of the sub 32 group row (arg1)
		///
		/// Missing file or unreadable line falls back to the defaults.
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

		private static int FriendGroup()
		{
			int g;
			return int.TryParse(FriendOpt("group", "0"), out g) ? g : 0;
		}

		// The u16 that goes into a sub 39 display row. It decides where the row
		// lands in the tree: 0 puts it at the top level (which is why the friend
		// looked like a group), 1 nests it under the node that sub 32 created.
		// Kept separate from `group` because sub 6's rec+0xA8 and this row key
		// may not want the same value.
		private static int FriendRowGroup()
		{
			int g;
			string v = FriendOpt("rowgroup", "");
			if (v.Length > 0 && int.TryParse(v, out g))
			{
				return g;
			}
			return FriendGroup();
		}

		// The bool that goes into a sub 39 display row.
		private static int FriendRowFlag()
		{
			int f;
			return int.TryParse(FriendOpt("rowflag", "0"), out f) ? f : 0;
		}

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
			TlWriter w = TlWriter.Bare(160);
			w.Ansi(nick);                              // rec+0x00
			w.U8(0);                                   // rec+0xCC blocked = false
			w.U8(0);                                   // rec+0xCD
			w.U8(status & 0xFF);                       // rec+0xC8 status (0 = offline)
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
			List<string> friends = FriendsOf(me);
			foreach (string nick in friends)
			{
				Send(stream, link, Community(6, FriendEntry(nick, 0, FriendGroup()), wide));
			}
			TlLog.Info("community friend roster replayed " + friends.Count + " rows");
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
		/// the node key. Both strings stay configurable from friendopt.ini so
		/// the pair can be swapped without a rebuild.
		/// </summary>
		private static void SendFriendGroup(NetworkStream stream, TlLink link, bool wide)
		{
			TlWriter g = TlWriter.Bare(64);
			string a = FriendOpt("gname1", "Friends");
			string b = FriendOpt("gname2", "");
			g.Ansi(a).Ansi(b);
			Send(stream, link, Community(32, g.Payload(), wide));
			TlLog.Info("community friend group -> ('" + a + "', '" + b + "')");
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
			if (sub == 543)
			{
				if (reader.Remaining < 1)
				{
					return;
				}
				bool ready = reader.U8() != 0;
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
								break;
							}
						}
					}
				}
				byte[] status = new TlWriter((int)TlAgentPacket.READY_STATUS).U8(index).Bool(ready).Payload();
				List<int> users = RoomUsers(session.RoomId);
				if (users.Count == 0)
				{
					Send(stream, link, status);
				}
				else
				{
					SendRoomNotes(NotesFor(users, status));
				}
				TlLog.Info("room ready index " + index + " " + (ready ? 1 : 0));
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

		// 344 body. See the block comment above for the layout.
		//
		// ★ FROZEN v54 -- 固定回「任务 100，state=2（已完成）」一行。
		//
		//   v46..v53 这里有 questinfo=off/all/<n> 三种模式，现在全部收掉：
		//   - off 是「关掉功能」的开关，误配就整条功能消失，不留；
		//   - all 会把 DB 里所有已完成任务都报给客户端，但客户端这份列表的
		//     唯一用途就是判断书任务做没做，多报反而可能让它多刷任务行。
		//   所以行为固定成「恒报 100 已完成」，跟 v52 验证通过的完全一致。
		//
		//   ★ 注意：这份回包是「宣称」，不等于真的做过。真正的进度在
		//   tbluserquest，由 CompleteQuestOf 写、CompletedQuestsOf 读；
		//   371/380 的「首次弹窗」闸门用的就是 DB 里那条记录。
		// ==================================================================
		// ==================================================================
		// v69 -- 344(GET_QUEST_INFO_EX_OK) 真正回「这个账号做完过哪些任务」。
		//
		// v68 及以前这里硬编码只有 1 行（任务 100），注释里写着
		// 「QuestInfoBody 只发固定一条」。后果就是用户实测到的：
		//   一次性任务接过、做完过，重新登录照样能再接下来、再完成一次。
		//   因为客户端从 344 里只看到「100 完成了」，其它任务在它眼里
		//   全是「从没做过」。
		//
		// 而库里其实一直是记着的（tbluserquest.fdState=1 = 已完成，
		// 见 TlDb.EnsureQuestSchema 的注释），只是从来没发出去过。
		// 这里改成读全量，一条 24 字节：
		//   +0x00 u32 questNum
		//   +0x04 u32 questType   essennewquest.fdQuestType
		//                         1=通常 8=司書のガイド 9=錬金術 …
		//   +0x08 u32 0
		//   +0x0C u32 state       4 = 完了（v71 改正；以前发的 2 在客户端
		//                         是「受注中」，所以任务书里已完成的任务
		//                         全显示成進行中）
		//   +0x10 u32 0
		//   +0x14 u32 0
		//
		// 任务 100 仍然强制包含：童话书那条链路依赖它在列表里。
		//
		// ★ v71b -- 这里改成回「这个账号有记录的全部任务」（fdState 0 和 1 都回），
		//   不再只回已完成的。原因见 362 处理里那条「map@+4 必须先有该任务」的注释：
		//   客户端 0x5CB530 在应用 362 之前会先 `map.find(questNum)` 查 this+4，
		//   查不到就打 "No NewQuest!!!" 直接跳过。而 this+4 这份「任务记录表」
		//   正是靠 344 灌进去的 —— 所以 344 必须先把这个玩家碰过的任务全列出来，
		//   后面的 362 才可能生效。
		// ==================================================================
		private static byte[] QuestInfoBody(Session session)
		{
			int userNum = session.AccountId ?? 0;
			int doneState = 4;
			int.TryParse(FriendOpt("questinfostate", "4"), out doneState);
			if (doneState <= 0)
			{
				doneState = 4;
			}
			List<TlQuestState> rows = new List<TlQuestState>();
			EnsureQuestState();
			if (Database != null && userNum > 0)
			{
				try
				{
					rows = Database.QuestStates(userNum);
				}
				catch (Exception ex)
				{
					TlLog.Warn("quest rows read failed: " + ex.Message);
					rows = new List<TlQuestState>();
				}
			}
			bool hasBook = false;
			for (int i = 0; i < rows.Count; i++)
			{
				if (rows[i].QuestNum == BookQuestNum)
				{
					hasBook = true;
					break;
				}
			}
			if (BookQuestNum > 0 && !hasBook)
			{
				rows.Add(new TlQuestState { QuestNum = BookQuestNum, QuestType = 1, State = 1 });
				rows.Sort(delegate(TlQuestState a, TlQuestState b) { return a.QuestNum.CompareTo(b.QuestNum); });
			}
			TlWriter w = TlWriter.Bare(4 + rows.Count * 24);
			w.U32((uint)rows.Count);
			List<string> shown = new List<string>(rows.Count);
			for (int i = 0; i < rows.Count; i++)
			{
				TlQuestState r = rows[i];
				int st = r.State >= 1 ? doneState : 1;
				w.U32((uint)r.QuestNum);                              // +0x00
				w.U32((uint)(r.QuestType > 0 ? r.QuestType : 1));      // +0x04
				w.U32(0);                                             // +0x08
				w.U32((uint)st);                                      // +0x0C state
				w.U32(0);                                             // +0x10
				w.U32(0);                                             // +0x14
				shown.Add(r.QuestNum + ":" + (st == doneState ? "done" : "open"));
			}
			TlLog.Info("quest info -> " + rows.Count + " row(s) ["
				+ string.Join(",", shown.ToArray()) + "]");
			return w.Payload();
		}

		// ==================================================================
		// v71 -- 362(GET_NEW_QUEST_STATE_OK) 回包。★ 状态值已按客户端反汇编改正。
		//
		// 客户端登录后只问一次 361，用这份列表重建任务管理器的状态表
		// （CTRNewQuestManager，map 在 this+0x54）。NPC 头上那个「!」和
		// 对话里的可接列表，就是按这张表判定的：state=0(未受注) 才摆出来。
		//
		// 链路（反汇编实证）：
		//   362 handler 0x5B1120  -> log "onRecvGetNewQuestStateOK Size=[%d]"
		//                         -> 0x5CB530(this=manager, packet)
		//   0x5CB530 逐条取 questNum@node+0x10、状态在 node+0x1C，
		//            查表命中后调 0x5C6C00(questNum, wireState)
		//   0x5C6C00 -> 0x5C2750(wireState) 得到内部状态并写回 map：
		//
		//        wire 1 -> 内部 2 = 受注中     （372 onRecvStartNewQuestOK 写的也是 2）
		//        wire 2 -> 内部 4 = 放棄済み   （onRecvGiveUpNewQuestOK 写 4）
		//        wire 3 -> 内部 3 = ?
		//        wire 4 -> 内部 5 = 完了       （onRecvCompleteNewQuestOK 写 5）
		//        其它   -> 0 = 未受注（还会顺手把这个任务从表里删掉）
		//
		// ★ 以前发的是 2，客户端理解成「放棄済み」——等于告诉它「这个任务你
		//   不要了」，于是 NPC 又把它摆出来。这才是 15:04/15:07 两次
		//   「153 个任务全报 s2、照样能接」的真正原因，不是格式错。
		//
		// 条目 24 字节（和 344 同构，questNum + 5 个 dword，状态在第 4 个 dword）：
		//   +0x00 questNum
		//   +0x04 questType
		//   +0x08 0
		//   +0x0C state        <- 客户端读的就是这里
		//   +0x10 0
		//   +0x14 0
		//
		// friendopt.ini:
		//     queststate=v2  (默认)  count + N×24B（正确格式）
		//     queststate=v1          count + N×20B（旧格式，留着做对照）
		//     queststate=v3          count + N×8B
		//     queststate=off         回 U32(0)，退回 v69 行为
		//     queststate=test        全部 153 个任务都报「完了」(wire 4)，探针用
		// ==================================================================
		private static byte[] QuestStateBody(Session session)
		{
			string mode = FriendOpt("queststate", "v2").ToLowerInvariant();
			if (mode == "off" || mode == "0" || mode == "false")
			{
				TlLog.Info("quest state -> off (U32 0)");
				return TlWriter.Bare(4).U32(0).Payload();
			}
			int userNum = session.AccountId ?? 0;
			List<TlQuestState> rows = new List<TlQuestState>();
			EnsureQuestState();
			if (Database != null && userNum > 0)
			{
				try
				{
					rows = Database.QuestStates(userNum);
				}
				catch (Exception ex)
				{
					TlLog.Warn("quest state read failed: " + ex.Message);
					rows = new List<TlQuestState>();
				}
			}
			int entry;
			if (mode == "v1")
			{
				entry = 20;
			}
			else if (mode == "v3")
			{
				entry = 8;
			}
			else
			{
				entry = 24;
			}
			// test -- 格式/语义探针：把 essennewquest 里**所有**任务都报成「完了」。
			// 客户端如果真按 362 建状态，NPC 就一个任务都不给。
			if (mode.StartsWith("test") && Database != null)
			{
				try
				{
					List<int> all = Database.AllQuestNums();
					rows = new List<TlQuestState>(all.Count);
					for (int i = 0; i < all.Count; i++)
					{
						rows.Add(new TlQuestState { QuestNum = all[i], QuestType = 1, State = 1 });
					}
				}
				catch (Exception ex)
				{
					TlLog.Warn("quest probe read failed: " + ex.Message);
				}
			}
			else if (mode != "v1" && mode != "v2" && mode != "v3")
			{
				mode = "v2";
			}
			TlWriter w = TlWriter.Bare(4 + rows.Count * entry);
			w.U32((uint)rows.Count);
			List<string> shown = new List<string>(rows.Count);
			for (int i = 0; i < rows.Count; i++)
			{
				TlQuestState r = rows[i];
				// wire 状态：4 = 完了，1 = 受注中。
				int st = r.State >= 1 ? 4 : 1;
				w.U32((uint)r.QuestNum);
				if (entry == 24)
				{
					w.U32((uint)(r.QuestType > 0 ? r.QuestType : 1));  // +0x04 type
					w.U32(0);                                          // +0x08
					w.U32((uint)st);                                   // +0x0C state
					w.U32(0);                                          // +0x10
					w.U32(0);                                          // +0x14
				}
				else if (entry == 8)
				{
					w.U32((uint)st);                                   // +0x04 state
				}
				else
				{
					w.U32((uint)st);                                   // +0x04 state
					w.U32(0);                                          // +0x08
					w.U32(0);                                          // +0x0C
					w.U32(0);                                          // +0x10
				}
				shown.Add(r.QuestNum + ":" + (st == 4 ? "done" : "open"));
			}
			TlLog.Info("quest state " + mode + " -> " + rows.Count + " row(s) ["
				+ string.Join(",", shown.ToArray()) + "]");
			return w.Payload();
		}

		// ==================================================================
		// v72 -- 374(CHANGE_NEW_QUEST_STATE_OK) 单条状态推送。★ 这才是让 NPC
		//        不再挂「!」的那条路。
		//
		// 为什么不能用 362 批量推：
		//   362 的应用函数 0x5CB530 在每条之前先
		//       mov esi,[node+0x10]      ; questNum
		//       lea ecx,[ebp+4]          ; manager+4 的「任务记录表」
		//       call 0x5BCC00            ; map::find
		//       je   0x5CB624            ; 查不到 -> 打 "No NewQuest!!!" 跳过
		//   所以 362 只能「改」不能「建」。登录瞬间那张表是空的，整份列表
		//   被一条条跳过，客户端状态表仍然是空的 —— NPC 自然全是「!」。
		//
		// 374 走的是另一条路：
		//   0x59C940 -> 0x5CEB90(this, questNum, wireState)
		//              -> 0x5C6C00(this, questNum, wireState)
		//                 wire 1..4 -> 内部 2/4/3/5，find-or-INSERT 写
		//                 manager+0x54，没有前置记录也照建。
		//
		// 载荷 8 字节：[questNum u32][wireState u32]
		//   wire 4 = 完了     -> NPC 不再摆出来，对话里也没有可接项
		//   wire 1 = 受注中   -> 同上，因为「进行中」不是「可接」
		//   wire 0 = 未受注   -> 会重新摆出来（千万别发）
		//
		// friendopt.ini:
		//   queststate374=1      (默认) 登录时按 tbluserquest 逐条推
		//   queststate374=0      关闭，退回只发 362 的旧行为
		//   queststate374max=N   最多推 N 条（默认 400，防止任务太多刷爆）
		// ==================================================================
		private static List<byte[]> QuestStateSyncPackets(Session session)
		{
			List<byte[]> list = new List<byte[]>();
			string mode = FriendOpt("queststate374", "1").Trim().ToLowerInvariant();
			if (mode == "0" || mode == "off" || mode == "false")
			{
				TlLog.Info("quest state 374 -> off");
				return list;
			}
			int userNum = session.AccountId ?? 0;
			if (Database == null || userNum <= 0)
			{
				return list;
			}
			List<TlQuestState> rows;
			try
			{
				EnsureQuestState();
				rows = Database.QuestStates(userNum);
			}
			catch (Exception ex)
			{
				TlLog.Warn("quest 374 read failed: " + ex.Message);
				return list;
			}
			int max = 400;
			int.TryParse(FriendOpt("queststate374max", "400"), out max);
			if (max <= 0)
			{
				max = 400;
			}
			int done = 0;
			int open = 0;
			List<string> shown = new List<string>(rows.Count);
			for (int i = 0; i < rows.Count && (done + open) < max; i++)
			{
				TlQuestState r = rows[i];
				if (r.QuestNum <= 0)
				{
					continue;
				}
				int wire = r.State >= 1 ? 4 : 1;
				if (wire == 4)
				{
					done++;
				}
				else
				{
					open++;
				}
				shown.Add(r.QuestNum + (wire == 4 ? ":done" : ":open"));
				list.Add(new TlWriter((int)TlAgentPacket.CHANGE_NEW_QUEST_STATE_OK)
					.U32((uint)r.QuestNum)
					.U32((uint)wire)
					.Payload());
			}
			TlLog.Info("quest state 374 -> " + list.Count + " packet(s) (done=" + done
				+ " open=" + open + ") [" + string.Join(",", shown.ToArray()) + "]");
			return list;
		}

		// ==================================================================
		// v72b -- 「任务完成」回包用哪个 opcode。
		//
		// 客户端 handler 表（0xB1D6E0，索引 = opcode - 249）实证：
		//   376 -> 0x59C980 -> 0x5C71A0
		//          日志 "CTRNewQuestManager::onRecvCompleteNewQuestOK QuestNum=[%d]"
		//          函数体：getQuestType(questNum) 为 10/12 时提前返回，
		//                  否则 log "setNewQuestState 1 ... state=5"，
		//                  再 find-or-insert 写 manager+0x54，state=5（完了）。
		//          ← 这才是 COMPLETE_NEW_QUEST_OK，载荷 1 个 u32。
		//
		//   380 -> 0x59CA00
		//          函数体第一句是 push ebx/ebp/esi/edi + call 0x8B5160，
		//          然后连读 [esp+0x2c] [esp+0x30] [esp+0x34] [esp+0x38]
		//          [esp+0x3c] 五个栈参数并做 vtable 调用。
		//          它根本不是任务回包 —— 拿 4 字节载荷去喂它，等于让它拿
		//          栈上的垃圾当任务号去刷任务管理器。
		//          ★ 这就是「老账号正常、新账号接不了任务」的原因：
		//            新账号第一次登录会走 344 的 firstTime 分支发 372+380，
		//            任务管理器被写坏之后，NPC 对话里就再也点不出任务了。
		//
		// friendopt.ini:
		//   questcomplete=376  (默认，正确)
		//   questcomplete=380  退回旧行为（对照/排查用）
		// ==================================================================
		private static int CompleteQuestOpcode()
		{
			int op = 376;
			int.TryParse(FriendOpt("questcomplete", "376").Trim(), out op);
			if (op <= 0)
			{
				op = 376;
			}
			return op;
		}

		// 单条：把一个任务的状态推给客户端。questNum<=0 时什么都不做。
		private static byte[] QuestStateOne(int questNum, int wireState)
		{
			if (questNum <= 0)
			{
				return null;
			}
			return new TlWriter((int)TlAgentPacket.CHANGE_NEW_QUEST_STATE_OK)
				.U32((uint)questNum)
				.U32((uint)wireState)
				.Payload();
		}

		// ==================================================================
		// v74 -- 任务条件进度表（366 / NEW_QUEST_UPDATE_ACCUMULABLE_POINT_OK）
		//
		// 【为什么需要这一段】
		//   「任务接得上、但永远完成不了、任务书里也是空白」的真因是：
		//   客户端判定「能否完成」用的是**本地静态条件表 + 服务端下发的达成值**。
		//   达成值只能由服务端推，而参考服务端从来没推过。
		//
		// 【客户端反汇编依据】
		//   op 366 handler = 0x59C800 -> 0x5CDA00(manager, questNum, condNum, point)
		//     日志 "CTRNewQuestManager::onRecvNewQuestUpdateAccumulablePointOK
		//           QuestNum=[%d], ConditionNum=[%d], Point=[%d]"
		//     函数体：
		//       find-or-insert  manager+0x60[condNum] = point
		//       0x5CCA00(questNum, condNum, point)   -> manager+0x84（DB 累计）
		//       查 manager+0x54[questNum] 的 state
		//         state==1(开放)  -> checkOpenNewQuest 0x5CCD20 + 0x5CD050
		//         其它            -> 0x5C3F30/0x5C3F80 判定后进 0x5CDB08
		//                            -> 0x5CCD20 + 0x5CC2C0
		//       0x5CC2C0 内部命中 0xB21890
		//         "checkCompleteNewQuest NewQuestNum=[%d], NewQuestConditionNum=[%d],
		//          GoalAchievedPoint=[%d], GoalPoint=[%d]"
		//         达成后打 0xB22008
		//         "onRecvNewQuestUpdateAccumulablePointOK CompleteNewQuest OK!!!"
		//         然后客户端自己发 379(COMPLETE_NEW_QUEST_REQ)。
		//   => 只要把每个完成条件的达成值推到 >= GoalPoint，任务就能完成。
		//
		// 【GoalPoint 从哪来】
		//   GoalPoint 是客户端本地数据，服务端 MySQL 的 essennewquest 只有 7 列、
		//   没有条件也没有目标值。所以这里直接从客户端 pkg 里把两张条件表导出来：
		//     tr4.pkg : script\usp_newQuest_script_questOpenCondition.txt
		//               script\usp_newQuest_script_questCompleteCondition.txt
		//   列：fdNum, fdQuestNum, fdType, fdOperatorType, fdGoalPoint,
		//       fdAccumulablePoint, fdConsume
		//   导出成 questcond.csv 放在服务端运行目录：
		//     questNum, kind(1=开放 2=完成), condNum, goalPoint, condType, operatorType
		//
		// 【friendopt.ini】
		//   questpoint=goal   (默认) 接取时把每个完成条件直接推成 GoalPoint，
		//                            任务立刻可交 —— 用来验证「完成之后不再给接」
		//   questpoint=zero   只推 0，把条件条目建出来但不推进（观察任务书能否渲染）
		//   questpoint=half   推 GoalPoint/2
		//   questpoint=off    完全不推（退回 v73 行为）
		//   questpointopen=0  连「开放条件」也一起推（默认 1，只推完成条件）
		//   questcondfile=questcond.csv   条件表文件名
		// ==================================================================
		private sealed class QuestCond
		{
			public int QuestNum;
			public int Kind;      // 1 = 开放条件, 2 = 完成条件
			public int CondNum;
			public int GoalPoint;
			public int CondType;
			public int OperatorType;
		}

		private static Dictionary<int, List<QuestCond>> _questCondByQuest;
		private static string _questCondFile;
		private static DateTime _questCondStamp;

		private static Dictionary<int, List<QuestCond>> QuestCondTable()
		{
			string file = FriendOpt("questcondfile", "questcond.csv").Trim();
			if (string.IsNullOrEmpty(file))
			{
				file = "questcond.csv";
			}
			string path = file;
			if (!Path.IsPathRooted(path))
			{
				path = Path.Combine(Environment.CurrentDirectory, file);
			}
			DateTime stamp = DateTime.MinValue;
			try
			{
				if (File.Exists(path))
				{
					stamp = File.GetLastWriteTimeUtc(path);
				}
			}
			catch
			{
			}
			if (_questCondByQuest != null && _questCondFile == path && _questCondStamp == stamp)
			{
				return _questCondByQuest;
			}
			Dictionary<int, List<QuestCond>> map = new Dictionary<int, List<QuestCond>>();
			int rows = 0;
			try
			{
				if (!File.Exists(path))
				{
					TlLog.Warn("questcond: file not found -> " + path);
				}
				else
				{
					string[] lines = File.ReadAllLines(path);
					for (int i = 0; i < lines.Length; i++)
					{
						string line = lines[i].Trim();
						if (line.Length == 0 || line[0] == '#')
						{
							continue;
						}
						string[] p = line.Split(',');
						if (p.Length < 4)
						{
							continue;
						}
						QuestCond c = new QuestCond();
						if (!int.TryParse(p[0].Trim(), out c.QuestNum)) { continue; }
						if (!int.TryParse(p[1].Trim(), out c.Kind)) { continue; }
						if (!int.TryParse(p[2].Trim(), out c.CondNum)) { continue; }
						if (!int.TryParse(p[3].Trim(), out c.GoalPoint)) { continue; }
						c.CondType = p.Length > 4 ? ParseIntOr(p[4], 0) : 0;
						c.OperatorType = p.Length > 5 ? ParseIntOr(p[5], 0) : 0;
						if (c.QuestNum <= 0 || c.CondNum <= 0)
						{
							continue;
						}
						List<QuestCond> list;
						if (!map.TryGetValue(c.QuestNum, out list))
						{
							list = new List<QuestCond>();
							map[c.QuestNum] = list;
						}
						list.Add(c);
						rows++;
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("questcond read failed: " + ex.Message);
			}
			_questCondByQuest = map;
			_questCondFile = path;
			_questCondStamp = stamp;
			TlLog.Info("questcond -> " + rows + " row(s), " + map.Count + " quest(s) from " + path);
			return map;
		}

		private static int ParseIntOr(string s, int fallback)
		{
			int v;
			if (int.TryParse((s ?? "").Trim(), out v))
			{
				return v;
			}
			return fallback;
		}

		// 单条 366：把一个条件的达成值推给客户端。
		private static byte[] QuestPointOne(int questNum, int condNum, int point)
		{
			if (questNum <= 0 || condNum <= 0)
			{
				return null;
			}
			return new TlWriter((int)TlAgentPacket.NEW_QUEST_UPDATE_ACCUMULABLE_POINT_OK)
				.U32((uint)questNum)
				.U32((uint)condNum)
				.U32((uint)point)
				.Payload();
		}

		// 一个任务的全部条件进度包。
		//
		// includeOpen 决定是否连「开放条件」一起推。默认只推完成条件：
		// 开放条件推满会让客户端认为后续任务也「已开放」，副作用比收益大。
		//
		// modeOverride 为 null 时用 friendopt.ini 的 questpoint；
		// 登录补推会显式传 "zero"，避免「一登录就把所有已接任务全部完成」。
		private static List<byte[]> QuestProgressPackets(int questNum, bool includeOpen)
		{
			return QuestProgressPackets(questNum, includeOpen, null);
		}

		private static List<byte[]> QuestProgressPackets(int questNum, bool includeOpen, string modeOverride)
		{
			List<byte[]> list = new List<byte[]>();
			if (questNum <= 0)
			{
				return list;
			}
			string mode = modeOverride;
			if (string.IsNullOrEmpty(mode))
			{
				mode = FriendOpt("questpoint", "goal").Trim().ToLowerInvariant();
			}
			if (mode == "0" || mode == "off" || mode == "false")
			{
				return list;
			}
			List<QuestCond> conds;
			if (!QuestCondTable().TryGetValue(questNum, out conds) || conds == null || conds.Count == 0)
			{
				TlLog.Info("quest point " + questNum + " -> no condition row (questcond.csv)");
				return list;
			}
			List<string> shown = new List<string>(conds.Count);
			for (int i = 0; i < conds.Count; i++)
			{
				QuestCond c = conds[i];
				if (c.Kind == 1 && !includeOpen)
				{
					continue;
				}
				int point;
				if (mode == "zero")
				{
					point = 0;
				}
				else if (mode == "half")
				{
					point = c.GoalPoint > 0 ? c.GoalPoint / 2 : 0;
				}
				else
				{
					// goal（默认）：直接顶到目标值。
					// GoalPoint==0 的条件（例如 fdType=0/fdOperatorType=4 的占位行）
					// 推 0 就够，推 1 反而可能越界。
					point = c.GoalPoint;
				}
				byte[] one = QuestPointOne(questNum, c.CondNum, point);
				if (one != null)
				{
					list.Add(one);
					shown.Add(c.CondNum + "=" + point + "/" + c.GoalPoint);
				}
			}
			TlLog.Info("quest point " + questNum + " -> " + list.Count + " packet(s) mode=" + mode
				+ " [" + string.Join(",", shown.ToArray()) + "]");
			return list;
		}

		// 登录时把「進行中」任务的已有条件进度补推一遍。
		//
		// 为什么需要：366 是单条推送，客户端不会持久化达成值；
		// 重登之后 manager+0x60 是空的，任务书里的进度条会回到 0/目标值，
		// 任务也就重新变成「不可完成」。这里按 tbluserquest 里 fdState=0 的行
		// 逐条补推，等价于「把服务端记录的任务进度恢复给客户端」。
		//
		// friendopt.ini:
		//   questpointlogin=1  (默认) 开
		//   questpointlogin=0  关（只在接取那一刻推）
		//   questpointloginmax=N 最多处理 N 个任务（默认 60）
		//   questpointloginmode=zero (默认) 只推 0，把条件条目建出来但不推进
		//                        goal        按 questpoint 的规则推（会让已接任务
		//                                    一登录就全部变成可交，慎用）
		private static List<byte[]> QuestProgressAtLogin(Session session)
		{
			List<byte[]> list = new List<byte[]>();
			string mode = FriendOpt("questpointlogin", "1").Trim().ToLowerInvariant();
			if (mode == "0" || mode == "off" || mode == "false")
			{
				return list;
			}
			string loginMode = FriendOpt("questpointloginmode", "zero").Trim().ToLowerInvariant();
			if (loginMode != "goal" && loginMode != "half")
			{
				loginMode = "zero";
			}
			int userNum = session.AccountId ?? 0;
			if (Database == null || userNum <= 0)
			{
				return list;
			}
			List<TlQuestState> rows;
			try
			{
				EnsureQuestState();
				rows = Database.QuestStates(userNum);
			}
			catch (Exception ex)
			{
				TlLog.Warn("quest point login read failed: " + ex.Message);
				return list;
			}
			int max = 60;
			int.TryParse(FriendOpt("questpointloginmax", "60"), out max);
			if (max <= 0)
			{
				max = 60;
			}
			int handled = 0;
			List<string> shown = new List<string>();
			for (int i = 0; i < rows.Count && handled < max; i++)
			{
				TlQuestState r = rows[i];
				// 只补「進行中」（fdState=0）。已完成的任务不需要进度。
				if (r.QuestNum <= 0 || r.State >= 1)
				{
					continue;
				}
				List<byte[]> one = QuestProgressPackets(r.QuestNum, false, loginMode);
				if (one.Count == 0)
				{
					continue;
				}
				handled++;
				shown.Add(r.QuestNum + ":" + one.Count);
				list.AddRange(one);
			}
			TlLog.Info("quest point login -> " + handled + " quest(s), " + list.Count
				+ " packet(s) [" + string.Join(",", shown.ToArray()) + "]");
			return list;
		}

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
			bool exists;
			lock (FarmStateLock)
			{
				exists = FarmNames.ContainsKey(userNum);
			}
			if (exists)
			{
				return;
			}
			SetFarmNameOf(userNum, string.IsNullOrEmpty(nickname) ? ("Farm" + userNum) : nickname);
			FarmCreatedOf(userNum);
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
							if (isPending)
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
							(isPending ? pending : accepted)[key] = names;
						}
					}
				}
				catch (Exception)
				{
				}
				FriendList = accepted;
				PendingList = pending;
			}
		}

		private static void SaveFriendState()
		{
			try
			{
				List<string> lines = new List<string>();
				lines.Add("# TalesLand friends. A:<usernum>=accepted  P:<usernum>=waiting");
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

		private static List<string> PendingOf(int userNum)
		{
			// Kept for the sub 29 log line only. Nothing is ever queued, so a
			// stale "P:" line in friendstate.ini cannot resurrect the login
			// popup.
			return new List<string>();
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
			// Requests are no longer queued: sub 2 makes the friendship mutual
			// and pushes sub 3 to the other client immediately. A queue here
			// only produced stale rows that the client re-announced on every
			// login (and which could never be accepted, because sub 30 only
			// carries a name, not a request id).
			if (nickname != null && nickname.Length > 0)
			{
				TlLog.Info("community pending skipped for " + userNum + " '" + nickname + "'");
			}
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

		/// <summary>
		/// MY_FARM_COLLECTION_LIST_OK (424) body: u32 count, then
		/// count * (u32 itemId, u8 flag). See FarmCollectionIds for the
		/// client-side proof of the layout.
		///
		/// friendopt.ini:
		///   farmbook=all   (default) every entry flagged collected -> full book
		///   farmbook=none  every entry flagged 0 (all "not yet collected")
		///   farmbook=off   bare U32(0), the old (empty book) behaviour
		/// </summary>
		private static byte[] FarmCollectionBody()
		{
			string mode = FriendOpt("farmbook", "all").Trim().ToLowerInvariant();
			if (mode == "off")
			{
				TlLog.Info("farm collection list -> off (bare U32 0, old behaviour)");
				return TlWriter.Bare(8).U32(0).Payload();
			}
			bool have = mode != "none";
			TlWriter w = TlWriter.Bare(16 + FarmCollectionIds.Length * 5);
			w.U32((uint)FarmCollectionIds.Length);
			for (int i = 0; i < FarmCollectionIds.Length; i++)
			{
				w.U32((uint)FarmCollectionIds[i]);
				w.Bool(have);
			}
			TlLog.Info("farm collection list -> " + FarmCollectionIds.Length
				+ " rows flag=" + (have ? 1 : 0) + " (farmbook=" + mode + ")");
			return w.Payload();
		}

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
			// 租期。两个 u64 填同一个活的时间戳：
			//
			//   +0x48 -- MyFarmJoin(0x8059E4) 拿它减 now，差值必须非负，否则
			//            跳到 0x805A02 去开 gui\farm\FarmTicketBuy.gui，而这个
			//            gui 在本版本任何 pkg 里都不存在 ->「Cannot open file」。
			//   +0x50 -- 农场窗口当成「农场日期」打印的那个槽。
			//
			// 实机上「第一个 2099 + 第二个生成日」仍然被判成过期，所以两个槽
			// 一律填同一个期限。FarmDays()==0 时它是 2099-12-31 00:00 UTC 的
			// unix 毫秒，无论客户端比哪个槽都远在未来。
			// ------------------------------------------------------------------
			ulong periodA = FarmDeadlineUnixMs();
			ulong periodB = periodA;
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
				+ " a=" + periodA + " b=" + periodB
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
		// v39: the mode is the tab the CLIENT asked for. farmlistmode is now
		// only an override for experiments (-1 = echo the request word).
		private static int FarmListMode(int tab)
		{
			int v;
			if (!int.TryParse(FriendOpt("farmlistmode", "-1").Trim(), out v) || v < -1 || v > 3)
			{
				v = -1;
			}
			if (v >= 0)
			{
				return v;
			}
			return (tab < 0 || tab > 3) ? 1 : tab;
		}

		// A / B are the two words mode 1 hands to the window at vtable+0x3B0
		// (mode 0 handed them at +0x34/+0x40 instead). Defaults are total=1,
		// page=0; friendopt.ini farmlistab=<a>,<b> overrides them for testing.
		private static void FarmListHeader(TlWriter w, int mode, int count)
		{
			w.U32((uint)mode);
			string ab = FriendOpt("farmlistab", "").Trim();
			int a = count;
			int b = 0;
			if (ab.Length > 0)
			{
				string[] parts = ab.Split(',');
				int parsed;
				if (parts.Length >= 1 && int.TryParse(parts[0].Trim(), out parsed))
				{
					a = parsed;
				}
				if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out parsed))
				{
					b = parsed;
				}
			}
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
		private static byte[] FarmListRow(int farmUnique, TlDb db, Session session, int tab)
		{
			string farmName = FarmNameOf(farmUnique, NicknameOf(db, session.AccountId ?? 0));
			if (string.IsNullOrEmpty(farmName))
			{
				farmName = farmUnique > 0 ? ("Farm" + farmUnique) : "Farm";
			}
			string owner = NicknameOf(db, session.AccountId ?? 0);
			int max = FarmMaxOf(farmUnique);
			int occupants = RoomUsers(900000 + GameKindFarm + farmUnique).Count;
			int talkType = 1;
			int.TryParse(FriendOpt("farmtalktype", "1").Trim(), out talkType);
			if (talkType < 1)
			{
				talkType = 1;
			}
			int mapType = 0;
			int.TryParse(FriendOpt("farmmaptype", "0").Trim(), out mapType);
			int mode = FarmListMode(tab);
			TlWriter w = TlWriter.Bare(256);
			FarmListHeader(w, mode, 1);                 // mode + A + B + count (+C for mode 0)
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
			byte[] row = w.Payload();
			if (FarmDiag())
			{
				string hex = HexOf(row, 0, row.Length);
				if (hex != _lastListRowHex)
				{
					_lastListRowHex = hex;
					TlLog.Info("farm list row len=" + row.Length + " hex=" + hex);
				}
			}
			return row;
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
			int talkType = 1;
			int.TryParse(FriendOpt("farmtalktype", "1").Trim(), out talkType);
			if (talkType < 1)
			{
				talkType = 1;
			}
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
			// helper) or clamps to its own constant. friendopt.ini now exposes the
			// value so it can be pinned down without a rebuild:
			//   farmroommax=auto   (default) send FarmMaxOf(farm)
			//   farmroommax=+2     add 2 (tests the "reserved slots" theory: 20 -> 20)
			//   farmroommax=22     send an absolute value
			int roomMax = FarmMaxOf(farmUnique);
			string roomMaxOpt = FriendOpt("farmroommax", "auto").Trim().ToLowerInvariant();
			if (roomMaxOpt.Length > 1 && (roomMaxOpt[0] == '+' || roomMaxOpt[0] == '-'))
			{
				int delta;
				if (int.TryParse(roomMaxOpt, out delta))
				{
					roomMax = Math.Max(2, Math.Min(255, roomMax + delta));
				}
			}
			else if (roomMaxOpt != "auto")
			{
				int fixedMax;
				if (int.TryParse(roomMaxOpt, out fixedMax) && fixedMax >= 2 && fixedMax <= 255)
				{
					roomMax = fixedMax;
				}
			}
			TlLog.Info("farm room enter farm=" + farmUnique + " room=" + roomId
				+ " storedMax=" + FarmMaxOf(farmUnique) + " hudMax=" + roomMax
				+ " (farmroommax=" + roomMaxOpt + ")");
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
			// v29 -------------------------------------------------------
			// The client asks for three farm switches through
			// 0x93D7A0(ServerSetting::find(key, default)):
			//
			//   EnableEnterFarm   default "true"
			//   CheckFarmPeirod   default "1"    <- note the original typo
			//
			// 0x93D7A0 returns the CALLER'S DEFAULT when the key is absent
			// (0x402C90 only writes "not found ServerSettingKey : %s(default:%s)"
			// to the log; the string it returns is the default). So a missing
			// CheckFarmPeirod does NOT disable the check -- it ENABLES it.
			//
			// With the check on, three separate places compare a 64-bit value
			// copied from myFarm+0x48 (the FIRST u64 of the op 18 farm struct)
			// against "now" and pop MSG_FARM_EXPIRED_PERIOD when it is in the
			// past:
			//   0x805A0E  MyFarmJoin            (park clown -> my farm)
			//   0x85837E  farm window
			//   0x6E42B2  shared farm helper
			//
			// tblserversettinginfo has only 11 rows and none of them is
			// CheckFarmPeirod, so the client falls back to "1" and runs the
			// check. We can inject it explicitly, but v29 did that by default
			// and the client hung at LOADING right after, so the default is
			// now "keep" = send exactly what the DB holds (v28 behaviour).
			//
			// friendopt.ini:  farmperiod=0    -> force CheckFarmPeirod=0  (DEFAULT, v37)
			//                 farmperiod=1    -> force CheckFarmPeirod=1
			//                 farmperiod=keep -> send exactly what the DB holds
			//
			// v37: the default flipped from "keep" to "0" because the packet
			// format bug above meant the value NEVER reached the client anyway.
			// With the type word fixed, 0 now really does disable the check,
			// which is what makes a farm permanent and removes the
			// MSG_CREATE_FARM_OK popup (see 0x8053C6: `cmp eax,1 / jne` --
			// the popup only fires when CheckFarmPeirod == 1).
			string period = FriendOpt("farmperiod", "0").Trim().ToLowerInvariant();
			bool inject = period == "0" || period == "1";
			List<KeyValuePair<string, string>> rows = new List<KeyValuePair<string, string>>();
			bool hasPeriod = false;
			foreach (KeyValuePair<string, string> row in db.ClientSettings)
			{
				if (string.Equals(row.Key, "CheckFarmPeirod", StringComparison.OrdinalIgnoreCase))
				{
					hasPeriod = true;
					rows.Add(inject
						? new KeyValuePair<string, string>(row.Key, period)
						: row);
				}
				else
				{
					rows.Add(row);
				}
			}
			if (inject && !hasPeriod)
			{
				rows.Add(new KeyValuePair<string, string>("CheckFarmPeirod", period));
			}
			// ------------------------------------------------------------------
			// v37: EVERY ENTRY NEEDS A LEADING U32 TYPE WORD.
			//
			// Client parse site is the vtable method at 0x953500 (reached from
			// the login packet dispatcher, not the farm table 0x952F40). Its
			// loop is:
			//
			//   0x954379  read U32              -> count
			//   0x9543C0  read U32              -> entry TYPE
			//   0x9543D7  read STRING (0x919560)-> key
			//   0x9543E5  read STRING (0x919560)-> value
			//   0x9543F0  switch (type)
			//             1 -> 0x4044F0 map[key] = value   (at +0x1EFB0)
			//             2 -> 0x4044F0 map[key] = value
			//             3 -> 0x40E9C0 find + 0x403C00 insert
			//             other -> ignored
			//
			// We used to write count + (key,value) with NO type word, so the
			// client read the key's own u32 length prefix as the type (a huge
			// number, never 1/2/3 -> entry dropped) and then re-synchronised
			// two bytes into the string. Every single setting was garbage, the
			// "GetUserSystemInfo" lookup at 0x9542D9 always fell back to its
			// default, and any key we tried to inject was silently discarded.
			// That is the real reason v29's CheckFarmPeirod=0 "hung at
			// LOADING": the injected row changed the byte count, so the
			// desynchronised reader walked further into the packet.
			//
			// Type 1 is the plain string-map assignment and is what the retail
			// AgentServer sent (WriteBIG5Fixed_shortSize pair preceded by the
			// type word).
			// ------------------------------------------------------------------
			TlWriter w = new TlWriter((int)TlAgentPacket.SERVER_SETTING_INFO).U32(rows.Count);
			foreach (KeyValuePair<string, string> row in rows)
			{
				// FROZEN v37 -- 这个 U32 是每条的 TYPE 字段，删了整包设置就废了。
				// 客户端 0x9543C0 先读它再读 key/value，switch(type) 只认 1/2/3。
				w.U32(1);
				w.String(row.Key).String(row.Value ?? "");
			}
			TlLog.Info("server settings " + rows.Count + " rows, farmperiod=" + period
				+ " periodSent=" + (inject ? period : "db")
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
			// The old build wrote the nickname into the first slot, so the
			// window's name box stayed empty. friendopt.ini:
			//   uinick=both  (default) nick in both slots - name always shows
			//   uinick=swap  guild empty, nick in the second slot (clean)
			//   uinick=all   nick in every string slot, to find out which one
			//                the window's name box actually reads
			string nickMode = FriendOpt("uinick", "both");
			string slotA = nickMode == "swap" ? "" : shown;   // obj+0x1C
			string slotB = shown;                             // obj+0x00
			string slotC = nickMode == "all" ? shown : "";    // obj+0x38
			string slotD = nickMode == "all" ? shown : "";    // obj+0x54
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
