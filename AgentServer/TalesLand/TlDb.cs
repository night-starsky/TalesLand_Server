using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using MySql.Data.MySqlClient;

namespace TalesLand
{
	// ==================================================================
	// ★ v134 -- 一次性任务的真实状态机（替掉 v80 的 bool Completed）
	//
	// v80 把状态压成一个 bool，DB 只能存 0/1，表达不了客户端的三种状态。
	// 客户端的 wire -> internal 映射器 0x5C2750 已逐条读出（字节实证）：
	//
	//     0x5C2750  mov ecx,[esp+4]      ; wire
	//     0x5C2754  xor eax,eax          ; 默认 0
	//     0x5C2756  dec ecx              ; wire-1
	//     0x5C2757  cmp ecx,3
	//     0x5C275A  ja  0x5C2780         ; wire>4 -> 返回 0，客户端【删行】
	//     0x5C275C  jmp [ecx*4+0x5C2784]
	//     跳转表 0x5C2784 = 0x5C2763 / 0x5C276B / 0x5C2773 / 0x5C277B
	//       0x5C2763 -> mov eax,2        wire 1 = 受注中
	//       0x5C276B -> mov eax,4        wire 2 = 放棄済み
	//       0x5C2773 -> mov eax,3        wire 3 = 遂行中
	//       0x5C277B -> mov eax,5        wire 4 = 完了
	//
	// 也就是说内部值域是 {0,2,3,4,5}，DB 直接存内部值，比存 wire 更不容易错。
	// ==================================================================
	internal static class QuestPhase
	{
		// 未受注 / 客户端会删行
		public const int None = 0;

		// 受注中（客户端 internal 2，wire 1）
		public const int Accepted = 2;

		// 遂行中（客户端 internal 3，wire 3）
		public const int Progress = 3;

		// 放棄済み（客户端 internal 4，wire 2）。服务端不使用，仅占位。
		public const int GivenUp = 4;

		// 完了（客户端 internal 5，wire 4）—— UI 上的「完成」
		public const int Completed = 5;

		// internal -> wire（写 344/362 整表行、374 状态包时用）
		public static int WireOf(int phase)
		{
			if (phase == Accepted) return 1;
			if (phase == GivenUp) return 2;
			if (phase == Progress) return 3;
			if (phase == Completed) return 4;
			return 0;
		}

		// wire -> internal（读客户端/历史数据时用）
		public static int PhaseOf(int wire)
		{
			if (wire == 1) return Accepted;
			if (wire == 2) return GivenUp;
			if (wire == 3) return Progress;
			if (wire == 4) return Completed;
			return None;
		}
	}

	internal sealed class TlQuestState
	{
		public int QuestNum;
		public int QuestType;

		// 客户端内部状态值，取 QuestPhase 里的常量。
		// 旧字段 Completed 保留为只读派生属性，避免已冻结逻辑大改。
		public int Phase;

		public bool Completed
		{
			get { return Phase == QuestPhase.Completed; }
		}
	}

	public sealed class TlItem
	{
		public int ItemNum;
		public int FdCharacter;
		public int FdPosition;
		public int FdItemKind;
		public bool Equipped;
		public int AcquiredAt;
		public long ExpireUnix;
	}

	/// <summary>
	/// One row of tbluserfarm (v58). Mirrors farmstate.ini's
	/// id=name|public|talking|max|created plus the columns the retail farm
	/// tables carried (owner, notice, password, map type).
	/// </summary>
	public sealed class TlFarmRow
	{
		public int FarmUnique;
		public int OwnerNum;
		public string Name = "";
		public bool Public = true;
		public bool Talking;
		public int MaxUsers = 20;
		public long CreatedUnixMs;
		public string Notice = "";
		public string Password = "";
		public int MapType;
	}

	public sealed class TlCapsulePrize
	{
		public int Index;
		public int ItemNum;
		public int Count;
		public int Max;
	}

	public sealed class TlGift
	{
		public int Id;
		public string Sender;
		public int ItemNum;
		public DateTime SentAt;
		public string Memo;
	}

	public sealed class TlCharacter
	{
		public int Id;
		public int AccountId;
		public string Nickname;
		public int ModelId;
		public int BaseModelId;
		public int CreatorSetNum;
		public int Money;
		public int Experience;
		public List<TlItem> Items = new List<TlItem>();
	}

	public sealed class TlCreatable
	{
		public int SetNum;
		public int ModelId;
		public int[] Styles = new int[11];
	}

	public sealed class TlCatalogueItem
	{
		public int ItemNum;
		public int FdType;
		public int FdCharacter;
		public int FdPosition;
		public int FdItemKind;
		public int GameMoney;
		public int Cash;
		public int GrantItemNum;
		public int LeaseDays;
	}

	public sealed class TlMixResult
	{
		public bool Ok;
		public byte Reason;
		public int ItemNum;
		public List<KeyValuePair<int, int>> Attrs = new List<KeyValuePair<int, int>>();
	}

	public sealed class TlDb
	{
		private readonly string _cs;
		private readonly Dictionary<int, TlCreatable> _creatable = new Dictionary<int, TlCreatable>();
		private readonly List<TlCatalogueItem> _catalogue = new List<TlCatalogueItem>();
		private readonly Dictionary<int, List<TlCapsulePrize>> _capsule = new Dictionary<int, List<TlCapsulePrize>>();
		private readonly Dictionary<int, HashSet<int>> _licenseMissions = new Dictionary<int, HashSet<int>>();

		// condType=22 rows from questcond.csv: the quest completes when the player
		// HOLDS the item named in goalPoint. The server never seeded these items,
		// so 165 completion conditions were permanently unsatisfiable.
		private readonly Dictionary<int, List<int>> _questHoldItems = new Dictionary<int, List<int>>();

		public List<KeyValuePair<string, string>> ClientSettings = new List<KeyValuePair<string, string>>();

		public TlDb(string connectionString)
		{
			_cs = connectionString;
			LoadStep("essencreatablechacter", LoadCreatable);
			LoadStep("tblavataritemdesc", LoadCatalogue);
			LoadStep("settingcapsulemachineitemlist", LoadCapsule);
			LoadStep("tblserversettinginfo", LoadSettings);
			LoadStep("tblgamelicenseinfo", LoadLicenses);
			LoadQuestConditions();
			TlLog.Info("talesland_db creatable=" + _creatable.Count + " avatar rows=" + _catalogue.Count
				+ " capsule machines=" + _capsule.Count + " settings=" + ClientSettings.Count
				+ " licenses=" + _licenseMissions.Count
				+ " holdItemQuests=" + _questHoldItems.Count);
		}

		// questcond.csv lives next to AgentServer.exe. Columns:
		//   questNum, kind(1=open,2=complete), condNum, goalPoint, condType, operatorType
		// Only condType=22 matters here: goalPoint is an item number the player must
		// physically own. kind=2 only, because a "have" condition is a completion test.
		//
		// The file is also committed under database/, so a fresh checkout works
		// without copying it by hand. Search order: exe dir, then database/ next
		// to it, then the repo layout.
		private void LoadQuestConditions()
		{
			string dir = System.IO.Path.GetDirectoryName(
				System.Reflection.Assembly.GetEntryAssembly().Location) ?? ".";
			string[] candidates = new string[]
			{
				System.IO.Path.Combine(dir, "questcond.csv"),
				System.IO.Path.Combine(dir, "database", "questcond.csv"),
				System.IO.Path.Combine(dir, "..", "database", "questcond.csv"),
				System.IO.Path.Combine(dir, "..", "..", "database", "questcond.csv")
			};
			string path = null;
			foreach (string candidate in candidates)
			{
				if (System.IO.File.Exists(candidate))
				{
					path = candidate;
					break;
				}
			}
			if (path == null)
			{
				TlLog.Warn("questcond.csv not found (searched exe dir and database/), quest hold-item seeding disabled");
				return;
			}
			TlLog.Info("questcond.csv source=" + System.IO.Path.GetFullPath(path));
			int rows = 0;
			foreach (string raw in System.IO.File.ReadAllLines(path))
			{
				string line = raw.Trim();
				if (line.Length == 0 || line[0] == '#')
				{
					continue;
				}
				string[] f = line.Split(',');
				if (f.Length < 5)
				{
					continue;
				}
				int quest, kind, goal, condType;
				if (!int.TryParse(f[0].Trim(), out quest) || !int.TryParse(f[1].Trim(), out kind)
					|| !int.TryParse(f[3].Trim(), out goal) || !int.TryParse(f[4].Trim(), out condType))
				{
					continue;
				}
				if (kind != 2 || condType != 22 || quest <= 0 || goal <= 0)
				{
					continue;
				}
				List<int> items;
				if (!_questHoldItems.TryGetValue(quest, out items))
				{
					items = new List<int>();
					_questHoldItems[quest] = items;
				}
				if (!items.Contains(goal))
				{
					items.Add(goal);
				}
				rows++;
			}
			TlLog.Info("questcond.csv condType=22 rows=" + rows + " quests=" + _questHoldItems.Count);
		}

		public List<int> HoldItemsFor(int questNum)
		{
			List<int> items;
			return _questHoldItems.TryGetValue(questNum, out items) ? items : new List<int>();
		}

		// Quests accepted before this build have fdState=0 but no seeded item, so
		// StartQuest will never run for them again. Top up on login: only rows the
		// player still has open, and only items they do not already own.
		public int EnsureQuestHoldItems(int userNum)
		{
			if (userNum <= 0 || _questHoldItems.Count == 0) return 0;
			int seeded = 0;
			List<int> open = new List<int>();
			foreach (TlQuestState row in QuestStates(userNum))
			{
				if (!row.Completed) open.Add(row.QuestNum);
			}
			if (open.Count == 0) return 0;
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				foreach (int questNum in open)
				{
					foreach (int itemNum in HoldItemsFor(questNum))
					{
						if (OwnedItemCount(userNum, itemNum) > 0) continue;
						TlCatalogueItem desc = FindItem(itemNum);
						if (desc == null) continue;
						int days = desc.LeaseDays > 0 ? desc.LeaseDays : 36500;
						StoreOwned(c, tx, userNum, itemNum, desc.FdCharacter, days);
						seeded++;
						TlLog.Info("quest hold item topped up user=" + userNum + " quest=" + questNum + " item=" + itemNum);
					}
				}
				tx.Commit();
			}
			return seeded;
		}

		private static void LoadStep(string table, Action load)
		{
			try
			{
				load();
			}
			catch (Exception ex)
			{
				throw new InvalidOperationException("talesland_db load failed on " + table + ": " + ex.GetType().Name + ": " + ex.Message, ex);
			}
		}

		public bool HasLicense(int type)
		{
			return _licenseMissions.ContainsKey(type);
		}

		public bool HasLicenseMission(int type, int mission)
		{
			HashSet<int> missions;
			return _licenseMissions.TryGetValue(type, out missions) && missions.Contains(mission);
		}

		private MySqlConnection Open()
		{
			MySqlConnection c = new MySqlConnection(_cs);
			try
			{
				c.Open();
			}
			catch (Exception ex)
			{
				c.Dispose();
				throw new InvalidOperationException("MySQL open failed (" + DbTarget(_cs) + "): " + ex.GetType().Name + ": " + ex.Message, ex);
			}
			return c;
		}

		private static string DbTarget(string connectionString)
		{
			try
			{
				MySqlConnectionStringBuilder b = new MySqlConnectionStringBuilder(connectionString);
				return b.Server + ":" + b.Port + "/" + b.Database + " user=" + b.UserID;
			}
			catch
			{
				return "unreadable connection string";
			}
		}

		private void LoadLicenses()
		{
			try
			{
				using (MySqlConnection c = Open())
				{
					using (MySqlCommand cmd = new MySqlCommand("SELECT fdNum FROM tblgamelicenseinfo", c))
					using (MySqlDataReader rd = cmd.ExecuteReader())
					{
						while (rd.Read())
						{
							int type = ToInt(rd, 0);
							if (!_licenseMissions.ContainsKey(type))
							{
								_licenseMissions[type] = new HashSet<int>();
							}
						}
					}
					using (MySqlCommand cmd = new MySqlCommand("SELECT fdLicenseNum, fdMissionNum FROM tblgamelicensemapinfo", c))
					using (MySqlDataReader rd = cmd.ExecuteReader())
					{
						while (rd.Read())
						{
							int type = ToInt(rd, 0);
							int mission = ToInt(rd, 1);
							HashSet<int> missions;
							if (!_licenseMissions.TryGetValue(type, out missions))
							{
								missions = new HashSet<int>();
								_licenseMissions[type] = missions;
							}
							missions.Add(mission);
						}
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("license tables: " + ex.Message);
			}
		}

		private void LoadCreatable()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT `type`,`character`,`head`,`top`,`down`,`foot`,`achead`,`acfoot`,`achand`,`acback`,`acneck`,`pet`,`expnd` FROM essencreatablechacter ORDER BY `type`", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					TlCreatable row = new TlCreatable();
					row.SetNum = ToInt(rd, 0);
					row.ModelId = ToInt(rd, 1);
					for (int i = 0; i < 11; i++)
					{
						row.Styles[i] = ToInt(rd, 2 + i);
					}
					_creatable[row.SetNum] = row;
				}
			}
		}

		private void LoadCatalogue()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdItemNum, fdType, fdCharacter, fdPosition, fdItemKind, fdGameMoney, fdCash, fdItemName FROM tblavataritemdesc ORDER BY fdItemNum", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					TlCatalogueItem row = new TlCatalogueItem
					{
						ItemNum = ToInt(rd, 0),
						FdType = ToInt(rd, 1),
						FdCharacter = ToInt(rd, 2),
						FdPosition = ToInt(rd, 3),
						FdItemKind = ToInt(rd, 4),
						GameMoney = ToInt(rd, 5),
						Cash = ToInt(rd, 6),
						GrantItemNum = ToInt(rd, 0),
						LeaseDays = PeriodDays(rd.IsDBNull(7) ? "" : rd.GetString(7))
					};
					_catalogue.Add(row);
				}
			}
			BindPeriodTickets();
		}

		/// <summary>
		/// A type-3 shop row is a day ticket ("… 1日"). The wearable is the nearest preceding type-2 row.
		/// </summary>
		private void BindPeriodTickets()
		{
			TlCatalogueItem wear = null;
			foreach (TlCatalogueItem row in _catalogue)
			{
				if (row.FdType == 2)
				{
					wear = row;
					continue;
				}
				if (row.FdType == 3 && row.LeaseDays > 0 && wear != null)
				{
					row.GrantItemNum = wear.ItemNum;
				}
			}
		}

		private static int PeriodDays(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return 0;
			}
			StringBuilder plain = new StringBuilder(name.Length);
			foreach (char ch in name)
			{
				plain.Append(ch >= '０' && ch <= '９' ? (char)('0' + (ch - '０')) : ch);
			}
			string text = plain.ToString();
			int mark = text.LastIndexOf('日');
			if (mark <= 0)
			{
				return 0;
			}
			int start = mark;
			while (start > 0 && text[start - 1] >= '0' && text[start - 1] <= '9')
			{
				start--;
			}
			if (start == mark)
			{
				return 0;
			}
			int days;
			if (!int.TryParse(text.Substring(start, mark - start), out days) || days <= 0 || days > 3650)
			{
				return 0;
			}
			return days;
		}

		private void LoadCapsule()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT s.fdMachineNum, s.fdLevel, s.fdItemNum, s.fdItemMax, " +
				"CASE WHEN IFNULL(g.fdItemCount,0) > 0 THEN g.fdItemCount WHEN s.fdItemMax > 0 THEN s.fdItemMax ELSE 1 END " +
				"FROM settingcapsulemachineitemlist s " +
				"LEFT JOIN gamedatacapsulemachineitemcount g ON g.fdMachineNum=s.fdMachineNum AND g.fdItemNum=s.fdItemNum " +
				"ORDER BY s.fdMachineNum, s.fdLevel, s.fdItemNum", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					int machine = ToInt(rd, 0);
					List<TlCapsulePrize> list;
					if (!_capsule.TryGetValue(machine, out list))
					{
						list = new List<TlCapsulePrize>();
						_capsule[machine] = list;
					}
					int max = ToInt(rd, 3);
					int count = ToInt(rd, 4);
					if (count < 1)
					{
						count = max > 0 ? max : 1;
					}
					if (max < count)
					{
						max = count;
					}
					list.Add(new TlCapsulePrize
					{
						Index = list.Count,
						ItemNum = ToInt(rd, 2),
						Count = count,
						Max = max
					});
				}
			}
		}

		public List<TlCapsulePrize> CapsulePrizes(int machine)
		{
			List<TlCapsulePrize> rows;
			if (machine > 0 && _capsule.TryGetValue(machine, out rows))
			{
				return rows;
			}
			return new List<TlCapsulePrize>();
		}

		public void ReloadSettings()
		{
			LoadSettings();
		}

		public int CountMaps()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand("SELECT COUNT(*) FROM tblmapinfo", c))
			{
				return Convert.ToInt32(cmd.ExecuteScalar());
			}
		}

		private void LoadSettings()
		{
			ClientSettings = new List<KeyValuePair<string, string>>();
			HashSet<string> seen = new HashSet<string>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdKey, fdValue, fdLiveValue FROM tblserversettinginfo ORDER BY fdNum", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					if (rd.IsDBNull(0))
					{
						continue;
					}
					string key = rd.GetString(0);
					if (!seen.Add(key))
					{
						continue;
					}
					string live = rd.IsDBNull(2) ? "" : rd.GetString(2);
					string value = rd.IsDBNull(1) ? "" : rd.GetString(1);
					ClientSettings.Add(new KeyValuePair<string, string>(key, live.Length > 0 ? live : value));
				}
			}
		}

		private static int ToInt(MySqlDataReader rd, int i)
		{
			if (rd.IsDBNull(i))
			{
				return 0;
			}
			int n;
			int.TryParse(Convert.ToString(rd.GetValue(i)), out n);
			return n;
		}

		public int Login(string loginKey, string password, out bool rejected)
		{
			rejected = false;
			if (string.IsNullOrEmpty(loginKey) || password == null)
			{
				rejected = true;
				return 0;
			}
			using (MySqlConnection c = Open())
			{
				string stored = null;
				using (MySqlCommand read = new MySqlCommand(
					"SELECT fdPassword FROM userinfofrompublisher WHERE fdUserID=@k LIMIT 1", c))
				{
					read.Parameters.AddWithValue("@k", loginKey);
					object v = read.ExecuteScalar();
					if (v != null && v != DBNull.Value)
					{
						stored = Convert.ToString(v) ?? "";
					}
				}
				if (stored == null)
				{
					using (MySqlCommand pub = new MySqlCommand(
						"INSERT INTO userinfofrompublisher (fdUserID, fdPassword) VALUES (@k, @p)", c))
					{
						pub.Parameters.AddWithValue("@k", loginKey);
						pub.Parameters.AddWithValue("@p", PasswordStore(password));
						pub.ExecuteNonQuery();
					}
				}
				else if (stored.Length > 0 && !PasswordMatches(stored, password))
				{
					rejected = true;
					return 0;
				}
				else if (stored.Length == 0 && password.Length > 0)
				{
					using (MySqlCommand set = new MySqlCommand(
						"UPDATE userinfofrompublisher SET fdPassword=@p WHERE fdUserID=@k AND fdPassword=''", c))
					{
						set.Parameters.AddWithValue("@k", loginKey);
						set.Parameters.AddWithValue("@p", PasswordStore(password));
						set.ExecuteNonQuery();
					}
				}
				int userNum;
				using (MySqlCommand find = new MySqlCommand("SELECT fdUserNum FROM userinfo WHERE fdUID=@k LIMIT 1", c))
				{
					find.Parameters.AddWithValue("@k", loginKey);
					object id = find.ExecuteScalar();
					if (id != null && id != DBNull.Value)
					{
						userNum = Convert.ToInt32(id);
					}
					else
					{
						using (MySqlCommand ins = new MySqlCommand("INSERT INTO userinfo (fdUID, fdNickname) VALUES (@k, NULL)", c))
						{
							ins.Parameters.AddWithValue("@k", loginKey);
							ins.ExecuteNonQuery();
							userNum = (int)ins.LastInsertedId;
						}
					}
				}
				using (MySqlCommand game = new MySqlCommand(
					"INSERT INTO userinfogame (fdUserNum, fdExp, fdGameMoney, fdAvatarCharacterSettingNum, fdLikeable) VALUES (@id,0,0,0,0) " +
					"ON DUPLICATE KEY UPDATE fdUserNum=fdUserNum", c))
				{
					game.Parameters.AddWithValue("@id", userNum);
					game.ExecuteNonQuery();
				}
				return userNum;
			}
		}

		private static bool PasswordMatches(string stored, string typed)
		{
			if (stored == typed)
			{
				return true;
			}
			string ascii = Md5Hex(typed, Encoding.ASCII);
			if (string.Equals(stored, ascii, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			string utf = Md5Hex(typed, Encoding.UTF8);
			return utf != ascii && string.Equals(stored, utf, StringComparison.OrdinalIgnoreCase);
		}

		private static string PasswordStore(string typed)
		{
			bool ascii = true;
			for (int i = 0; i < typed.Length; i++)
			{
				if (typed[i] > 127)
				{
					ascii = false;
					break;
				}
			}
			return Md5Hex(typed, ascii ? Encoding.ASCII : Encoding.UTF8);
		}

		private static string Md5Hex(string text, Encoding encoding)
		{
			using (MD5 md5 = MD5.Create())
			{
				byte[] hash = md5.ComputeHash(encoding.GetBytes(text));
				StringBuilder sb = new StringBuilder(hash.Length * 2);
				for (int i = 0; i < hash.Length; i++)
				{
					sb.Append(hash[i].ToString("x2"));
				}
				return sb.ToString();
			}
		}

		public void AddPlayReward(int userNum, int exp, int tr)
		{
			if (userNum <= 0 || (exp == 0 && tr == 0))
			{
				return;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"INSERT INTO userinfogame (fdUserNum, fdExp, fdGameMoney, fdAvatarCharacterSettingNum, fdLikeable) " +
				"VALUES (@u, @e, @m, 0, 0) " +
				"ON DUPLICATE KEY UPDATE fdExp=fdExp+@e, fdGameMoney=fdGameMoney+@m", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				cmd.Parameters.AddWithValue("@e", exp);
				cmd.Parameters.AddWithValue("@m", tr);
				cmd.ExecuteNonQuery();
			}
		}

		public int GetCash(int userNum)
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT IFNULL(p.fdCash,0) FROM userinfo u LEFT JOIN userinfofrompublisher p ON p.fdUserID=u.fdUID WHERE u.fdUserNum=@id", c))
			{
				cmd.Parameters.AddWithValue("@id", userNum);
				object v = cmd.ExecuteScalar();
				return v == null || v == DBNull.Value ? 0 : Convert.ToInt32(v);
			}
		}

		public List<TlCharacter> ListCharacters(int accountId)
		{
			List<TlCharacter> list = new List<TlCharacter>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT u.fdUserNum, IFNULL(u.fdNickname,''), IFNULL(g.fdAvatarCharacterSettingNum,0), IFNULL(g.fdGameMoney,0), IFNULL(g.fdExp,0) " +
				"FROM userinfo u LEFT JOIN userinfogame g ON g.fdUserNum=u.fdUserNum " +
				"WHERE u.fdUserNum=@a AND u.fdNickname IS NOT NULL AND u.fdNickname<>''", c))
			{
				cmd.Parameters.AddWithValue("@a", accountId);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						int setNum = rd.GetInt32(2);
						TlCreatable row;
						int model = _creatable.TryGetValue(setNum, out row) ? row.ModelId : 0;
						list.Add(new TlCharacter
						{
							Id = rd.GetInt32(0),
							AccountId = accountId,
							Nickname = rd.GetString(1),
							ModelId = model,
							BaseModelId = model,
							CreatorSetNum = setNum,
							Money = rd.GetInt32(3),
							Experience = Convert.ToInt32(Convert.ToInt64(rd.GetValue(4)))
						});
					}
				}
			}
			foreach (TlCharacter ch in list)
			{
				ch.Items = LoadItems(ch.Id);
				foreach (TlItem it in ch.Items)
				{
					if (it.Equipped && it.FdPosition == 0 && it.FdCharacter >= 201 && it.FdCharacter <= 205)
					{
						ch.ModelId = it.FdCharacter;
						break;
					}
				}
			}
			return list;
		}

		// Farm search support: resolve a nickname (or a raw user number) to a character row.
		// The returned Id is the farm unique number the client expects in 53 / 55.
		public TlCharacter FindByNickname(string nickname)
		{
			if (string.IsNullOrEmpty(nickname))
			{
				return null;
			}
			return FindOneCharacter(
				"SELECT u.fdUserNum, IFNULL(u.fdNickname,''), IFNULL(g.fdAvatarCharacterSettingNum,0), IFNULL(g.fdGameMoney,0), IFNULL(g.fdExp,0) " +
				"FROM userinfo u LEFT JOIN userinfogame g ON g.fdUserNum=u.fdUserNum " +
				"WHERE u.fdNickname=@a LIMIT 1", nickname);
		}

		public TlCharacter FindByUserNum(int userNum)
		{
			if (userNum <= 0)
			{
				return null;
			}
			return FindOneCharacter(
				"SELECT u.fdUserNum, IFNULL(u.fdNickname,''), IFNULL(g.fdAvatarCharacterSettingNum,0), IFNULL(g.fdGameMoney,0), IFNULL(g.fdExp,0) " +
				"FROM userinfo u LEFT JOIN userinfogame g ON g.fdUserNum=u.fdUserNum " +
				"WHERE u.fdUserNum=@a LIMIT 1", userNum);
		}

		private TlCharacter FindOneCharacter(string sql, object arg)
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(sql, c))
			{
				cmd.Parameters.AddWithValue("@a", arg);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					if (!rd.Read())
					{
						return null;
					}
					int setNum = rd.GetInt32(2);
					TlCreatable row;
					int model = _creatable.TryGetValue(setNum, out row) ? row.ModelId : 0;
					return new TlCharacter
					{
						Id = rd.GetInt32(0),
						AccountId = rd.GetInt32(0),
						Nickname = rd.GetString(1),
						ModelId = model,
						BaseModelId = model,
						CreatorSetNum = setNum,
						Money = rd.GetInt32(3),
						Experience = Convert.ToInt32(Convert.ToInt64(rd.GetValue(4)))
					};
				}
			}
		}

		private List<TlItem> LoadItems(int userNum)
		{
			List<TlItem> items = new List<TlItem>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdItemDescNum, fdCharacter, fdUsing, UNIX_TIMESTAMP(fdGotDateTime), UNIX_TIMESTAMP(fdExpireDateTime) FROM tblavatarusercharacter WHERE fdUserNum=@id", c))
			{
				cmd.Parameters.AddWithValue("@id", userNum);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						int itemNum = rd.GetInt32(0);
						int fdCharacter = rd.GetInt32(1);
						TlCatalogueItem desc = FindItem(itemNum);
						TlCatalogueItem shown = desc;
						if (desc != null && desc.GrantItemNum != desc.ItemNum)
						{
							shown = FindItem(desc.GrantItemNum) ?? desc;
							itemNum = shown.ItemNum;
						}
						items.Add(new TlItem
						{
							ItemNum = itemNum,
							FdCharacter = shown != null ? shown.FdCharacter : fdCharacter,
							FdPosition = shown != null ? shown.FdPosition : 0,
							FdItemKind = shown != null ? shown.FdItemKind : 0,
							Equipped = rd.GetInt32(2) != 0,
							AcquiredAt = rd.IsDBNull(3) ? 0 : Convert.ToInt32(rd.GetInt64(3)),
							ExpireUnix = rd.IsDBNull(4) ? 0 : rd.GetInt64(4)
						});
					}
				}
			}
			List<TlItem> unique = new List<TlItem>();
			foreach (TlItem it in items)
			{
				int at = unique.FindIndex(x => x.ItemNum == it.ItemNum);
				if (at < 0)
				{
					unique.Add(it);
					continue;
				}
				if (it.ExpireUnix > unique[at].ExpireUnix)
				{
					unique[at] = it;
				}
			}
			return unique;
		}

		public bool KnowsSet(int setNum)
		{
			return _creatable.ContainsKey(setNum);
		}

		/// <summary>
		/// Grant the creatable grid's worn items. Null when a nonzero cell has no catalogue row.
		/// </summary>
		public List<TlItem> ResolveGrant(int setNum, out int modelId)
		{
			modelId = 0;
			TlCreatable row;
			if (!_creatable.TryGetValue(setNum, out row))
			{
				return null;
			}
			modelId = row.ModelId;
			int[] positions = new int[] { 1, 2, 3, 4, 0, 0, 0, 0, 0, 0, 0 };
			List<TlItem> items = new List<TlItem>();
			int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
			for (int i = 0; i < 11; i++)
			{
				int style = row.Styles[i];
				if (style == 0)
				{
					continue;
				}
				int position = positions[i];
				if (position == 0)
				{
					return null;
				}
				TlCatalogueItem hit = null;
				foreach (TlCatalogueItem d in _catalogue)
				{
					if (d.FdCharacter == row.ModelId && d.FdPosition == position && d.FdItemKind == style)
					{
						hit = d;
						break;
					}
				}
				if (hit == null)
				{
					return null;
				}
				items.Add(new TlItem
				{
					ItemNum = hit.ItemNum,
					FdCharacter = hit.FdCharacter,
					FdPosition = hit.FdPosition,
					FdItemKind = hit.FdItemKind,
					Equipped = true,
					AcquiredAt = now
				});
			}
			foreach (TlCatalogueItem d in _catalogue)
			{
				if (d.FdCharacter == row.ModelId && d.FdPosition == 0 && d.FdItemKind == 0 && (d.FdType == 1 || d.FdType == 2))
				{
					bool have = false;
					foreach (TlItem owned in items)
					{
						if (owned.ItemNum == d.ItemNum)
						{
							have = true;
							break;
						}
					}
					if (!have)
					{
						items.Add(new TlItem
						{
							ItemNum = d.ItemNum,
							FdCharacter = d.FdCharacter,
							FdPosition = d.FdPosition,
							FdItemKind = d.FdItemKind,
							Equipped = false,
							AcquiredAt = now
						});
					}
					break;
				}
			}
			return items;
		}

		internal int OwnedItemCount(int userNum, int itemNum)
		{
			if (userNum <= 0 || itemNum <= 0) return 0;
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdCount FROM tblavatarusercharacter WHERE fdUserNum=@u AND fdItemDescNum=@n " +
				"AND fdCount>0 AND (fdExpireDateTime IS NULL OR fdExpireDateTime>NOW())", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				cmd.Parameters.AddWithValue("@n", itemNum);
				object value = cmd.ExecuteScalar();
				return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
			}
		}

		public List<KeyValuePair<int, int>> CardCounts(int userNum)
		{
			List<KeyValuePair<int, int>> cards = new List<KeyValuePair<int, int>>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				// V68 behaviour, verified working: kind-5 reads tblavataruser and
				// deliberately excludes character cards. Both tables hold identical
				// rows today, so this is kept as-is to avoid another regression.
				"SELECT u.fdItemDescNum, u.fdCount FROM tblavataruser u " +
				"JOIN tblavataritemdesc d ON d.fdItemNum=u.fdItemDescNum " +
				"WHERE u.fdUserNum=@u AND d.fdType=1 AND d.fdItemCategory<>1001 AND u.fdCount>0 " +
				"ORDER BY u.fdItemDescNum", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						cards.Add(new KeyValuePair<int, int>(rd.GetInt32(0), rd.GetInt32(1)));
					}
				}
			}
			return cards;
		}

		// ==================================================================
		// FROZEN v53 -- 任务进度落库（v46..v52 是写在 queststate.ini 里的）。
		//
		// ★ 为什么要搬进 DB：
		//   queststate.ini 是「唯一副本」，误删或被整理配置时改坏，任务完成记录
		//   就永久没了 —— 童话书退回未点亮、新手任务重复弹窗，都是这个后果。
		//   DB 跟着 talesland_db 一起备份/还原，而且玩家进度本来就该在 DB 里。
		//
		// ★ 表是幂等建的（CREATE TABLE IF NOT EXISTS），不用手工跑 SQL。
		//   命名沿用本库习惯：用户数据表 tbl 前缀、字段 fd 前缀。
		//
		// fdState: 0 = 已接取，1 = 已完成。
		//   留一列 fdCompleteDateTime 方便以后查「什么时候完成的」。
		// ==================================================================
		public void EnsureQuestSchema()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"CREATE TABLE IF NOT EXISTS `tbluserquest` (" +
				"`fdUserNum` BIGINT NOT NULL," +
				"`fdQuestNum` BIGINT NOT NULL," +
				"`fdState` TINYINT NOT NULL DEFAULT 1," +
				"`fdCompleteDateTime` DATETIME NULL," +
				"PRIMARY KEY (`fdUserNum`,`fdQuestNum`)," +
				"KEY `idx_user` (`fdUserNum`)" +
				") ENGINE=InnoDB DEFAULT CHARSET=utf8mb4", c))
			{
				cmd.ExecuteNonQuery();
			}
		}

		// 表里一共有几行 —— 只用来判断「要不要从 queststate.ini 做一次性迁移」。
		public long QuestRowCount()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand("SELECT COUNT(*) FROM `tbluserquest`", c))
			{
				return Convert.ToInt64(cmd.ExecuteScalar());
			}
		}

		// 某账号已完成的全部任务号，升序。
		public List<int> CompletedQuests(int userNum)
		{
			List<int> ids = new List<int>();
			if (userNum <= 0)
			{
				return ids;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				// v134：只能用「已完成」的值域，不能再用 fdState>=1。
				// 旧值 1 = 完成；新值 5 = 完了。2/3 是受注中/遂行中，必须排除。
				"SELECT `fdQuestNum` FROM `tbluserquest` WHERE `fdUserNum`=@u " +
				"AND (`fdState` = 1 OR `fdState` = 5) ORDER BY `fdQuestNum`", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						ids.Add(Convert.ToInt32(rd.GetValue(0)));
					}
				}
			}
			return ids;
		}

		internal List<TlQuestState> QuestStates(int userNum)
		{
			List<TlQuestState> rows = new List<TlQuestState>();
			if (userNum <= 0) return rows;
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT q.fdQuestNum, q.fdState, COALESCE(MAX(d.fdQuestType),1) FROM tbluserquest q " +
				"LEFT JOIN essennewquest d ON d.fdQuestNum=q.fdQuestNum WHERE q.fdUserNum=@u " +
				"GROUP BY q.fdQuestNum,q.fdState ORDER BY q.fdQuestNum", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						rows.Add(new TlQuestState
						{
							QuestNum = ToInt(rd, 0),
							// fdState 现在存的是客户端内部值（见 QuestPhase）。
							// 历史数据里 1 代表「已接取」，与 Accepted(2) 不同，
							// 这里做一次归一：1 -> Accepted。
							Phase = NormalizePhase(ToInt(rd, 1)),
							QuestType = ToInt(rd, 2)
						});
					}
				}
			}
			return rows;
		}

		// fdState 的历史与新语义（两者【值域不重叠】，所以映射无歧义）：
		//
		//   旧（v53..v133）：0 = 已接取，        1 = 已完成
		//   新（v134 起） ：2 = 受注中，3 = 遂行中，5 = 完了
		//
		// 新代码从不写 0/1，所以见到 0 一定是旧「已接取」，见到 1 一定是
		// 旧「已完成」。这里按此归一，不需要提前跑 SQL 迁移。
		// （若日后做了数据迁移，把 0->2 / 1->5 刷一遍即可，本函数仍然正确。）
		private static int NormalizePhase(int stored)
		{
			// 负数 = 「没有这条记录」，必须原样传出，调用方靠它判断 372 失败。
			if (stored < 0) return stored;
			if (stored == 0) return QuestPhase.Accepted;   // 旧：已接取
			if (stored == 1) return QuestPhase.Completed;  // 旧：已完成
			if (stored == QuestPhase.Accepted) return QuestPhase.Accepted;
			if (stored == QuestPhase.Progress) return QuestPhase.Progress;
			if (stored == QuestPhase.Completed) return QuestPhase.Completed;
			if (stored == QuestPhase.GivenUp) return QuestPhase.GivenUp;
			return QuestPhase.None;
		}

		// Repeated starts resume the stored state, never undo completion.
		internal int StartQuest(int userNum, int questNum)
		{
			if (userNum <= 0 || questNum <= 0) return -1;
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				int inserted;
				using (MySqlCommand write = new MySqlCommand(
					// v134：新接取写 Accepted(2)，不再写 0。重复接取保持原状态不变。
					"INSERT INTO tbluserquest (fdUserNum,fdQuestNum,fdState,fdCompleteDateTime) " +
					"SELECT @u,@q,2,NULL FROM DUAL WHERE EXISTS (SELECT 1 FROM essennewquest WHERE fdQuestNum=@q) " +
					"ON DUPLICATE KEY UPDATE fdState=tbluserquest.fdState", c, tx))
				{
					write.Parameters.AddWithValue("@u", userNum);
					write.Parameters.AddWithValue("@q", questNum);
					// 1 = 新插入；2 = 命中重复键（已存在）；0 = 任务号不存在
					inserted = write.ExecuteNonQuery();
				}
				int state;
				using (MySqlCommand read = new MySqlCommand(
					"SELECT fdState FROM tbluserquest WHERE fdUserNum=@u AND fdQuestNum=@q FOR UPDATE", c, tx))
				{
					read.Parameters.AddWithValue("@u", userNum);
					read.Parameters.AddWithValue("@q", questNum);
					object value = read.ExecuteScalar();
					state = value == null || value == DBNull.Value ? -1 : Convert.ToInt32(value);
				}
				// 只有「本次新插入」才播种持有道具，避免每次重登重复发。
				if (inserted == 1)
				{
					// condType=22 quests complete by HOLDING an item, and the client
					// never reports porting it in. Seed the required items when the
					// quest is accepted, so the condition is satisfiable and survives
					// a relog. Entitlement is the accept row itself, so this runs once.
					foreach (int itemNum in HoldItemsFor(questNum))
					{
						TlCatalogueItem desc = FindItem(itemNum);
						if (desc == null)
						{
							TlLog.Warn("quest " + questNum + " hold item " + itemNum + " missing in tblavataritemdesc");
							continue;
						}
						int days = desc.LeaseDays > 0 ? desc.LeaseDays : 36500;
						StoreOwned(c, tx, userNum, itemNum, desc.FdCharacter, days);
						TlLog.Info("quest hold item seeded user=" + userNum + " quest=" + questNum
							+ " item=" + itemNum);
					}
				}
				tx.Commit();
				// ★ v136：返回归一后的 QuestPhase 值，不是原始 DB 值。
				//   否则旧数据里的 1（旧「已完成」）会被调用方当成「已接取」，
				//   导致已完成的旧任务被 371 重置回受注中。
				return NormalizePhase(state);
			}
		}

		// 返回【变更前】的状态（QuestPhase 值），-1 表示没有接取记录。
		// 调用方据此判断这次是否真的发生了「接取 -> 完成」的跃迁，
		// 只有跃迁才需要下发奖励（512），重复完成不再重复发奖。
		internal int FinishAcceptedQuest(int userNum, int questNum)
		{
			if (userNum <= 0 || questNum <= 0) return -1;
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				int raw;
				using (MySqlCommand read = new MySqlCommand(
					"SELECT fdState FROM tbluserquest WHERE fdUserNum=@u AND fdQuestNum=@q FOR UPDATE", c, tx))
				{
					read.Parameters.AddWithValue("@u", userNum);
					read.Parameters.AddWithValue("@q", questNum);
					object value = read.ExecuteScalar();
					raw = value == null || value == DBNull.Value ? -1 : Convert.ToInt32(value);
				}
				int phase = raw < 0 ? -1 : NormalizePhase(raw);
				// 只要是「已接取但没完成」的任何状态（含历史 0/1）就推进到 完了(5)。
				if (phase != -1 && phase != QuestPhase.Completed)
				{
					using (MySqlCommand write = new MySqlCommand(
						"UPDATE tbluserquest SET fdState=5, fdCompleteDateTime=NOW() " +
						"WHERE fdUserNum=@u AND fdQuestNum=@q AND fdState<>5", c, tx))
					{
						write.Parameters.AddWithValue("@u", userNum);
						write.Parameters.AddWithValue("@q", questNum);
						write.ExecuteNonQuery();
					}
				}
				tx.Commit();
				return phase;
			}
		}

		// 记录任务进入「遂行中」(3)。客户端发 376 条件检查时调用。
		internal void MarkQuestProgress(int userNum, int questNum)
		{
			if (userNum <= 0 || questNum <= 0) return;
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"UPDATE tbluserquest SET fdState=3 WHERE fdUserNum=@u AND fdQuestNum=@q AND fdState=2", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				cmd.Parameters.AddWithValue("@q", questNum);
				cmd.ExecuteNonQuery();
			}
		}

		// ==================================================================
		// FROZEN v79 -- quest completion.
		//
		// V68 used INSERT IGNORE here. StartQuest writes (user,quest) with
		// fdState=0 the moment a player accepts, so the later INSERT IGNORE for
		// the same key was silently discarded and fdState never left 0. The
		// quest looked "in progress" forever and reset on every relog.
		//
		// FinishAcceptedQuest advances an existing fdState=0 row in a
		// transaction. This method is only for the V68 book unlock and the
		// legacy ini migration, which may need a completion row without an
		// accept row first; it preserves the original completion timestamp.
		// ==================================================================
		public bool CompleteQuest(int userNum, int questNum)
		{
			if (userNum <= 0 || questNum <= 0)
			{
				return false;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"INSERT INTO tbluserquest (fdUserNum,fdQuestNum,fdState,fdCompleteDateTime) VALUES (@u,@q,1,NOW()) " +
				"ON DUPLICATE KEY UPDATE fdCompleteDateTime=IF(fdState<1,VALUES(fdCompleteDateTime),fdCompleteDateTime), " +
				"fdState=GREATEST(fdState,1)", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				cmd.Parameters.AddWithValue("@q", questNum);
				return cmd.ExecuteNonQuery() > 0;
			}
		}

		// ==================================================================
		// v58 -- 农场数据表 tbluserfarm
		//
		// 农场原本只存在 farmstate.ini（id=name|public|talking|max|created）。
		// 用户指出「农场这种问题，就是缺数据表」，这里按 v53（tbluserquest）
		// 的同一套做法补上：DB 优先，ini 只做一次性迁移与兼容回写。
		// ==================================================================
		public void EnsureFarmSchema()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"CREATE TABLE IF NOT EXISTS `tbluserfarm` (" +
				"`fdFarmUnique` BIGINT NOT NULL," +
				"`fdOwnerNum` BIGINT NOT NULL DEFAULT 0," +
				"`fdName` VARCHAR(64) NOT NULL DEFAULT ''," +
				"`fdPublic` TINYINT NOT NULL DEFAULT 1," +
				"`fdTalking` TINYINT NOT NULL DEFAULT 0," +
				"`fdMaxUsers` INT NOT NULL DEFAULT 20," +
				"`fdCreatedUnixMs` BIGINT NOT NULL DEFAULT 0," +
				"`fdNotice` VARCHAR(255) NOT NULL DEFAULT ''," +
				"`fdPassword` VARCHAR(32) NOT NULL DEFAULT ''," +
				"`fdMapType` INT NOT NULL DEFAULT 0," +
				"`fdUpdateTime` DATETIME NULL," +
				"PRIMARY KEY (`fdFarmUnique`)," +
				"KEY `idx_owner` (`fdOwnerNum`)" +
				") ENGINE=InnoDB DEFAULT CHARSET=utf8mb4", c))
			{
				cmd.ExecuteNonQuery();
			}
		}

		public long FarmRowCount()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand("SELECT COUNT(*) FROM `tbluserfarm`", c))
			{
				return Convert.ToInt64(cmd.ExecuteScalar());
			}
		}

		// ------------------------------------------------------------------
		// v60 -- 给「v59 之前就存在的角色」补农场行。
		//
		// v59 只在 CREATE_CHARACTER_REQ 里插行，老帐号（本机是 userNum 1/2）
		// 从来没走过那条路，于是 tbluserfarm 里没有它们的行：
		//   · 别人从 TalesBook 点进它们的农场 -> ResolveFarmId 仍然回 userNum，
		//     但 FarmNameOf 只能回退成昵称，MaxUsers/created 全是默认值；
		//   · 一旦 SaveFarmState 跑一次，这些「凭空」的农场才被写进表，
		//     时间点是「今天」，跟真实建号时间不符。
		// 所以启动时按 userinfo 全表对齐一次，幂等，重复跑不会多插。
		//
		// 本服约定 farmUnique == fdUserNum（见 TlAgent.ResolveFarmId），
		// 因此 fdOwnerNum 直接填同一个值；created 取 userinfo.fdInsertTime
		// （服务器本地墙钟，与 TlAgent.AccountCreatedOf 的算法一致）。
		// ------------------------------------------------------------------
		public int BackfillFarms()
		{
			int inserted = 0;
			using (MySqlConnection c = Open())
			{
				using (MySqlCommand cmd = new MySqlCommand(
					"INSERT INTO `tbluserfarm` (`fdFarmUnique`,`fdOwnerNum`,`fdName`,`fdPublic`," +
					"`fdTalking`,`fdMaxUsers`,`fdCreatedUnixMs`,`fdNotice`,`fdPassword`," +
					"`fdMapType`,`fdUpdateTime`) " +
					"SELECT u.`fdUserNum`, u.`fdUserNum`, " +
					"IFNULL(NULLIF(u.`fdNickname`,''), CONCAT('Farm',u.`fdUserNum`)), " +
					"1,0,20, IFNULL(UNIX_TIMESTAMP(u.`fdInsertTime`),0)*1000, " +
					"'','',0,NOW() " +
					"FROM `userinfo` u LEFT JOIN `tbluserfarm` f " +
					"ON f.`fdFarmUnique` = u.`fdUserNum` " +
					"WHERE f.`fdFarmUnique` IS NULL", c))
				{
					inserted = cmd.ExecuteNonQuery();
				}
				// 早期迁移（v58 从 farmstate.ini 搬过来）没写 owner，补成约定值。
				using (MySqlCommand cmd = new MySqlCommand(
					"UPDATE `tbluserfarm` SET `fdOwnerNum`=`fdFarmUnique` " +
					"WHERE `fdOwnerNum`=0", c))
				{
					cmd.ExecuteNonQuery();
				}
			}
			return inserted;
		}

		/// <summary>
		/// All farm rows, keyed by farmUnique. OwnerNum is 0 when unknown.
		/// </summary>
		public Dictionary<int, TlFarmRow> LoadFarms()
		{
			Dictionary<int, TlFarmRow> rows = new Dictionary<int, TlFarmRow>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT `fdFarmUnique`,`fdOwnerNum`,`fdName`,`fdPublic`,`fdTalking`," +
				"`fdMaxUsers`,`fdCreatedUnixMs`,`fdNotice`,`fdPassword`,`fdMapType` " +
				"FROM `tbluserfarm`", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					TlFarmRow row = new TlFarmRow();
					row.FarmUnique = Convert.ToInt32(rd.GetValue(0));
					row.OwnerNum = Convert.ToInt32(rd.GetValue(1));
					row.Name = rd.IsDBNull(2) ? "" : rd.GetString(2);
					row.Public = Convert.ToInt32(rd.GetValue(3)) != 0;
					row.Talking = Convert.ToInt32(rd.GetValue(4)) != 0;
					row.MaxUsers = Convert.ToInt32(rd.GetValue(5));
					row.CreatedUnixMs = Convert.ToInt64(rd.GetValue(6));
					row.Notice = rd.IsDBNull(7) ? "" : rd.GetString(7);
					row.Password = rd.IsDBNull(8) ? "" : rd.GetString(8);
					row.MapType = Convert.ToInt32(rd.GetValue(9));
					rows[row.FarmUnique] = row;
				}
			}
			return rows;
		}

		public void UpsertFarm(TlFarmRow row)
		{
			if (row == null || row.FarmUnique <= 0)
			{
				return;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"INSERT INTO `tbluserfarm` (`fdFarmUnique`,`fdOwnerNum`,`fdName`,`fdPublic`," +
				"`fdTalking`,`fdMaxUsers`,`fdCreatedUnixMs`,`fdNotice`,`fdPassword`,`fdMapType`,`fdUpdateTime`) " +
				"VALUES (@u,@o,@n,@p,@t,@m,@c,@no,@pw,@mt,NOW()) " +
				"ON DUPLICATE KEY UPDATE `fdOwnerNum`=VALUES(`fdOwnerNum`),`fdName`=VALUES(`fdName`)," +
				"`fdPublic`=VALUES(`fdPublic`),`fdTalking`=VALUES(`fdTalking`)," +
				"`fdMaxUsers`=VALUES(`fdMaxUsers`),`fdCreatedUnixMs`=VALUES(`fdCreatedUnixMs`)," +
				// v60 -- 公告/密码/地形这三列目前没有内存副本（TlAgent.FarmRowOf
				// 只会填 0/空串），直接覆盖会把以后写进去的值擦掉。空值一律
				// 保留库里原值，非空才更新。
				"`fdNotice`=IF(VALUES(`fdNotice`)='',`fdNotice`,VALUES(`fdNotice`))," +
				"`fdPassword`=IF(VALUES(`fdPassword`)='',`fdPassword`,VALUES(`fdPassword`))," +
				"`fdMapType`=IF(VALUES(`fdMapType`)=0,`fdMapType`,VALUES(`fdMapType`))," +
				"`fdUpdateTime`=NOW()", c))
			{
				cmd.Parameters.AddWithValue("@u", row.FarmUnique);
				cmd.Parameters.AddWithValue("@o", row.OwnerNum);
				cmd.Parameters.AddWithValue("@n", row.Name ?? "");
				cmd.Parameters.AddWithValue("@p", row.Public ? 1 : 0);
				cmd.Parameters.AddWithValue("@t", row.Talking ? 1 : 0);
				cmd.Parameters.AddWithValue("@m", row.MaxUsers);
				cmd.Parameters.AddWithValue("@c", row.CreatedUnixMs);
				cmd.Parameters.AddWithValue("@no", row.Notice ?? "");
				cmd.Parameters.AddWithValue("@pw", row.Password ?? "");
				cmd.Parameters.AddWithValue("@mt", row.MapType);
				cmd.ExecuteNonQuery();
			}
		}

		// ==================================================================
		// v59 -- 农场佈置/購買的物件表 tbluserfarmitem
		//
		// 原本只存在 farmitems.ini（id=itemDesc,itemDesc,...），也就是
		// 「農場購買/佈置只改記憶體、沒寫資料庫」的那一半。現在按同一套
		// DB 優先模式補上。
		//
		// 目前 op 29（FARM_PLACE_FARM_ITEM_REQ）只帶 itemDescNum 清單，
		// 沒有座標；op 47/48（提交地圖擺放）還沒實作，所以 x/y/layer/rotate
		// 先建好欄位留著，等那兩條 op 接上再填。
		// ==================================================================
		public void EnsureFarmItemSchema()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"CREATE TABLE IF NOT EXISTS `tbluserfarmitem` (" +
				"`fdFarmUnique` BIGINT NOT NULL," +
				"`fdSeq` INT NOT NULL," +
				"`fdItemDescNum` INT NOT NULL," +
				"`fdPosX` INT NOT NULL DEFAULT 0," +
				"`fdPosY` INT NOT NULL DEFAULT 0," +
				"`fdLayer` INT NOT NULL DEFAULT 0," +
				"`fdRotate` INT NOT NULL DEFAULT 0," +
				"`fdRaw` BLOB NULL," +
				"`fdUpdateTime` DATETIME NULL," +
				"PRIMARY KEY (`fdFarmUnique`,`fdSeq`)," +
				"KEY `idx_item` (`fdItemDescNum`)" +
				") ENGINE=InnoDB DEFAULT CHARSET=utf8mb4", c))
			{
				cmd.ExecuteNonQuery();
			}
			// v144 -- 已存在的旧表补 fdRaw 列（80 字节原始摆设记录）。
			// op38 的每条记录就是客户端 push 进 [esi+0xA970] 的那 80 字节，
			// 只有原样存回来才能让「摆设后离开再进」还原位置/朝向/尺寸。
			try
			{
				using (MySqlConnection c = Open())
				using (MySqlCommand cmd = new MySqlCommand(
					"SELECT COUNT(*) FROM information_schema.COLUMNS " +
					"WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='tbluserfarmitem' AND COLUMN_NAME='fdRaw'", c))
				{
					if (Convert.ToInt64(cmd.ExecuteScalar()) == 0)
					{
						using (MySqlCommand alter = new MySqlCommand(
							"ALTER TABLE `tbluserfarmitem` ADD COLUMN `fdRaw` BLOB NULL", c))
						{
							alter.ExecuteNonQuery();
						}
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("tbluserfarmitem fdRaw column add failed: " + ex.Message);
			}
		}

		/// <summary>
		/// v144 -- 完整摆设记录（每行 80 字节，客户端 [esi+0xA970] 向量的元素）。
		/// 键 = fdFarmUnique，值 = 按 fdSeq 排序的 raw 块列表。
		/// </summary>
		public Dictionary<int, List<byte[]>> LoadFarmMapRows()
		{
			Dictionary<int, List<byte[]>> map = new Dictionary<int, List<byte[]>>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT `fdFarmUnique`,`fdRaw` FROM `tbluserfarmitem` " +
				"WHERE `fdRaw` IS NOT NULL ORDER BY `fdFarmUnique`,`fdSeq`", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					int farm = Convert.ToInt32(rd.GetValue(0));
					if (rd.IsDBNull(1))
					{
						continue;
					}
					byte[] raw = (byte[])rd.GetValue(1);
					if (raw == null || raw.Length != FarmMapRowSize)
					{
						continue;
					}
					List<byte[]> list;
					if (!map.TryGetValue(farm, out list))
					{
						list = new List<byte[]>();
						map[farm] = list;
					}
					list.Add(raw);
				}
			}
			return map;
		}

		/// <summary>
		/// v144 -- 整体替换一个农场的摆设记录（delete + insert，单事务）。
		/// rows 里每个元素必须是 80 字节；不足/超长的会被丢弃，避免污染客户端向量。
		/// </summary>
		public void ReplaceFarmMapRows(int farmUnique, List<byte[]> rows)
		{
			if (farmUnique <= 0)
			{
				return;
			}
			using (MySqlConnection c = Open())
			{
				using (MySqlTransaction tx = c.BeginTransaction())
				{
					using (MySqlCommand del = new MySqlCommand(
						"DELETE FROM `tbluserfarmitem` WHERE `fdFarmUnique`=@f", c, tx))
					{
						del.Parameters.AddWithValue("@f", farmUnique);
						del.ExecuteNonQuery();
					}
					if (rows != null)
					{
						for (int i = 0; i < rows.Count; i++)
						{
							byte[] raw = rows[i];
							if (raw == null || raw.Length != FarmMapRowSize)
							{
								continue;
							}
							// fdItemDescNum 取自 raw+0x08（参考 FarmMapInfo.ItemDescNum）
							int itemDesc = BitConverter.ToInt32(raw, 8);
							using (MySqlCommand ins = new MySqlCommand(
								"INSERT INTO `tbluserfarmitem` (`fdFarmUnique`,`fdSeq`,`fdItemDescNum`,`fdRaw`,`fdUpdateTime`) " +
								"VALUES (@f,@s,@i,@r,NOW())", c, tx))
							{
								ins.Parameters.AddWithValue("@f", farmUnique);
								ins.Parameters.AddWithValue("@s", i);
								ins.Parameters.AddWithValue("@i", itemDesc);
								ins.Parameters.AddWithValue("@r", raw);
								ins.ExecuteNonQuery();
							}
						}
					}
					tx.Commit();
				}
			}
		}

		// 客户端 [esi+0xA970] 向量的元素大小：0x939A00 `rep movsd ecx=0x14` = 80 字节。
		public const int FarmMapRowSize = 80;

		/// <summary>
		/// v145 -- 摆设的占地格数。来自 tblgamefarmmodelinfo.fdCellWidth/Height
		/// （255 行，按 fdItemDescNum 索引）。客户端从不上报坐标，服务端要自己
		/// 排格子就必须知道每件东西占多宽多高。
		/// 查不到时回 (1,1) —— 宁可按 1x1 摆，也不要 0x0（0x0 会让客户端
		/// 把它当成「不占格」的锚点物件，整件东西不显示）。
		/// </summary>
		public void FarmItemCellSize(int itemDescNum, out int width, out int height)
		{
			width = 1;
			height = 1;
			if (itemDescNum <= 0)
			{
				return;
			}
			try
			{
				using (MySqlConnection c = Open())
				using (MySqlCommand cmd = new MySqlCommand(
					"SELECT `fdCellWidth`,`fdCellHeight` FROM `tblgamefarmmodelinfo` " +
					"WHERE `fdItemDescNum`=@i LIMIT 1", c))
				{
					cmd.Parameters.AddWithValue("@i", itemDescNum);
					using (MySqlDataReader rd = cmd.ExecuteReader())
					{
						if (rd.Read())
						{
							int w = Convert.ToInt32(rd.GetValue(0));
							int h = Convert.ToInt32(rd.GetValue(1));
							if (w > 0 && w <= 32)
							{
								width = w;
							}
							if (h > 0 && h <= 32)
							{
								height = h;
							}
						}
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm item cell size failed item=" + itemDescNum + ": " + ex.Message);
			}
		}

		/// <summary>
		/// v145 -- 农场地图尺寸（tbluserfarm.fdMapType -> tblgamefarminfo.fdWidth/Height）。
		/// 实测 tblgamefarminfo 全部是 50x50（个别 50x52）。
		/// 摆放算法要在这个范围内找空格。
		/// </summary>
		/// <summary>
		/// v146 -- 农场地图类型（tbluserfarm.fdMapType）。
		/// 必须保证返回 1..12 的合法值：tblgamefarminfo.fdFarmtypeNum 只有 1..12，
		/// 0 是「无地图」，客户端拿到 0 会反复重载默认地图（进/出商店、仓库
		/// 都跑 LOADING 的根因）。查不到或非法一律回 1（日本基本地形）。
		/// </summary>
		public int FarmMapTypeOf(int farmUnique)
		{
			if (farmUnique <= 0)
			{
				return 1;
			}
			try
			{
				using (MySqlConnection c = Open())
				using (MySqlCommand cmd = new MySqlCommand(
					"SELECT `fdMapType` FROM `tbluserfarm` WHERE `fdFarmUnique`=@f LIMIT 1", c))
				{
					cmd.Parameters.AddWithValue("@f", farmUnique);
					object o = cmd.ExecuteScalar();
					if (o != null && o != DBNull.Value)
					{
						int t = Convert.ToInt32(o);
						if (t >= 1 && t <= 12)
						{
							return t;
						}
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm map type failed farm=" + farmUnique + ": " + ex.Message);
			}
			return 1;
		}

		public void FarmMapGridSize(int farmUnique, out int width, out int height)
		{
			width = 50;
			height = 50;
			if (farmUnique <= 0)
			{
				return;
			}
			try
			{
				using (MySqlConnection c = Open())
				using (MySqlCommand cmd = new MySqlCommand(
					"SELECT g.`fdWidth`,g.`fdHeight` FROM `tbluserfarm` u " +
					"JOIN `tblgamefarminfo` g ON g.`fdFarmtypeNum`=u.`fdMapType` " +
					"WHERE u.`fdFarmUnique`=@f LIMIT 1", c))
				{
					cmd.Parameters.AddWithValue("@f", farmUnique);
					using (MySqlDataReader rd = cmd.ExecuteReader())
					{
						if (rd.Read())
						{
							int w = Convert.ToInt32(rd.GetValue(0));
							int h = Convert.ToInt32(rd.GetValue(1));
							if (w > 0)
							{
								width = w;
							}
							if (h > 0)
							{
								height = h;
							}
						}
					}
				}
			}
			catch (Exception ex)
			{
				TlLog.Warn("farm map grid size failed farm=" + farmUnique + ": " + ex.Message);
			}
		}


		public long FarmItemRowCount()
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand("SELECT COUNT(*) FROM `tbluserfarmitem`", c))
			{
				return Convert.ToInt64(cmd.ExecuteScalar());
			}
		}

		public Dictionary<int, List<int>> LoadFarmItems()
		{
			Dictionary<int, List<int>> map = new Dictionary<int, List<int>>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT `fdFarmUnique`,`fdItemDescNum` FROM `tbluserfarmitem` " +
				"ORDER BY `fdFarmUnique`,`fdSeq`", c))
			using (MySqlDataReader rd = cmd.ExecuteReader())
			{
				while (rd.Read())
				{
					int farm = Convert.ToInt32(rd.GetValue(0));
					int item = Convert.ToInt32(rd.GetValue(1));
					List<int> list;
					if (!map.TryGetValue(farm, out list))
					{
						list = new List<int>();
						map[farm] = list;
					}
					list.Add(item);
				}
			}
			return map;
		}

		/// <summary>
		/// Replace one farm's placed-item list atomically (delete + insert).
		///
		/// v145 -- 关键修复：原实现 DELETE 掉整个农场的行为后只重插
		/// (fdFarmUnique, fdSeq, fdItemDescNum)，不带 fdRaw。而 op29（购买 /
		/// 摆放）每次都会走到这里，于是「每买一件东西，之前所有摆设的 80 字节
		/// 记录就被抹掉一次」—— 这是「摆设完离开农场就没了」的第二条成因。
		///
		/// 实测日志（01:40:06 -> 01:40:09）证实这条链：
		///   op29 count=2 ids=1616,1649  -> ReplaceFarmItems 清空全部 fdRaw
		///   op94 1616                    -> 摆设提交
		///   op34 farm=2                  -> 重载地图，库里已经没有 raw 了
		///
		/// 现在先在事务内把 (fdItemDescNum -> fdRaw) 读出来，重插时按
		/// itemDescNum 把 raw 原样带回去（同一 itemDescNum 有多件时按 fdSeq
		/// 顺序队列消费，保证不重复绑定）。
		/// </summary>
		public void ReplaceFarmItems(int farmUnique, List<int> items)
		{
			if (farmUnique <= 0)
			{
				return;
			}
			using (MySqlConnection c = Open())
			{
				using (MySqlTransaction tx = c.BeginTransaction())
				{
					// 1) 先把现有 fdRaw 按 itemDescNum 归组，供重插时原样带回。
					Dictionary<int, Queue<byte[]>> kept = new Dictionary<int, Queue<byte[]>>();
					using (MySqlCommand sel = new MySqlCommand(
						"SELECT `fdItemDescNum`,`fdRaw` FROM `tbluserfarmitem` " +
						"WHERE `fdFarmUnique`=@f AND `fdRaw` IS NOT NULL ORDER BY `fdSeq`", c, tx))
					{
						sel.Parameters.AddWithValue("@f", farmUnique);
						using (MySqlDataReader rd = sel.ExecuteReader())
						{
							while (rd.Read())
							{
								int num = Convert.ToInt32(rd.GetValue(0));
								if (rd.IsDBNull(1))
								{
									continue;
								}
								byte[] raw = (byte[])rd.GetValue(1);
								if (raw == null || raw.Length != FarmMapRowSize)
								{
									continue;
								}
								Queue<byte[]> q;
								if (!kept.TryGetValue(num, out q))
								{
									q = new Queue<byte[]>();
									kept[num] = q;
								}
								q.Enqueue(raw);
							}
						}
					}
					// 2) 清空后重插，fdRaw 有就带回，没有就 NULL。
					using (MySqlCommand del = new MySqlCommand(
						"DELETE FROM `tbluserfarmitem` WHERE `fdFarmUnique`=@f", c, tx))
					{
						del.Parameters.AddWithValue("@f", farmUnique);
						del.ExecuteNonQuery();
					}
					if (items != null)
					{
						for (int i = 0; i < items.Count; i++)
						{
							if (items[i] <= 0)
							{
								continue;
							}
							byte[] keepRaw = null;
							Queue<byte[]> bucket;
							if (kept.TryGetValue(items[i], out bucket) && bucket.Count > 0)
							{
								keepRaw = bucket.Dequeue();
							}
							using (MySqlCommand ins = new MySqlCommand(
								"INSERT INTO `tbluserfarmitem` " +
								"(`fdFarmUnique`,`fdSeq`,`fdItemDescNum`,`fdRaw`,`fdUpdateTime`) " +
								"VALUES (@f,@s,@i,@r,NOW())", c, tx))
							{
								ins.Parameters.AddWithValue("@f", farmUnique);
								ins.Parameters.AddWithValue("@s", i);
								ins.Parameters.AddWithValue("@i", items[i]);
								ins.Parameters.AddWithValue("@r", keepRaw);
								ins.ExecuteNonQuery();
							}
						}
					}
					tx.Commit();
				}
			}
		}

		/// <summary>
		/// Opcode 292 kind 3. The second string is the result item or the recipe card.
		/// Success is opcode 314 with the crafted item and its float attribute bits.
		/// </summary>
		public TlMixResult MixAlchemist(int userNum, int requestedItem)
		{
			TlMixResult fail = new TlMixResult();
			if (userNum <= 0 || requestedItem <= 0)
			{
				fail.Reason = 1;
				return fail;
			}
			int recipe = 0;
			int result = 0;
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdRecipeNum, fdResultItemDescNum FROM tblalchemist_recipe " +
				"WHERE fdResultItemDescNum=@n OR fdRecipeCardItemDescNum=@n LIMIT 1", c))
			{
				cmd.Parameters.AddWithValue("@n", requestedItem);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					if (!rd.Read())
					{
						fail.Reason = 1;
						return fail;
					}
					recipe = rd.GetInt32(0);
					result = rd.GetInt32(1);
				}
			}
			List<KeyValuePair<int, int>> sources = new List<KeyValuePair<int, int>>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdNeedItemDescNum, fdNeedCount FROM tblalchemist_recipesource WHERE fdRecipeNum=@r", c))
			{
				cmd.Parameters.AddWithValue("@r", recipe);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						sources.Add(new KeyValuePair<int, int>(rd.GetInt32(0), rd.GetInt32(1)));
					}
				}
			}
			if (sources.Count == 0)
			{
				fail.Reason = 6;
				return fail;
			}
			TlCatalogueItem made = FindItem(result);
			int character = made != null ? made.FdCharacter : 0;
			int days = made != null && made.LeaseDays > 0 ? made.LeaseDays : 30;
			int grade = MixGrade();
			List<KeyValuePair<int, int>> attrs = new List<KeyValuePair<int, int>>();
			List<KeyValuePair<int, decimal>> stored = new List<KeyValuePair<int, decimal>>();
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdProbability, fdAttrType, fdAttrValueMin, fdAttrValueMax " +
				"FROM tblalchemist_recipe_mix_condition WHERE fdRecipeNum=@r AND fdClass=@c", c))
			{
				cmd.Parameters.AddWithValue("@r", recipe);
				cmd.Parameters.AddWithValue("@c", grade);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					Random roll = new Random();
					while (rd.Read())
					{
						int probability = rd.GetInt32(0);
						if (probability < 100 && roll.Next(100) >= probability)
						{
							continue;
						}
						int attr = rd.GetInt32(1);
						decimal min = rd.GetDecimal(2);
						decimal max = rd.GetDecimal(3);
						decimal value = min;
						if (max > min)
						{
							value = min + (decimal)roll.NextDouble() * (max - min);
						}
						stored.Add(new KeyValuePair<int, decimal>(attr, value));
						attrs.Add(new KeyValuePair<int, int>(attr, FloatBits(value)));
					}
				}
			}
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				using (MySqlCommand owned = new MySqlCommand(
					"SELECT COALESCE(MAX(fdCount),0) FROM tblavatarusercharacter WHERE fdUserNum=@u AND fdItemDescNum=@n", c, tx))
				{
					owned.Parameters.AddWithValue("@u", userNum);
					owned.Parameters.AddWithValue("@n", result);
					int have = Convert.ToInt32(owned.ExecuteScalar());
					if (have > 0)
					{
						tx.Rollback();
						fail.Reason = 2;
						return fail;
					}
				}
				foreach (KeyValuePair<int, int> source in sources)
				{
					if (!SpendCard(c, tx, userNum, source.Key, source.Value))
					{
						tx.Rollback();
						fail.Reason = 3;
						return fail;
					}
				}
				StoreOwned(c, tx, userNum, result, character, days);
				foreach (KeyValuePair<int, decimal> attr in stored)
				{
					using (MySqlCommand ins = new MySqlCommand(
						"INSERT INTO tblavataruserattr (fdUserNum, fdItemDescNum, fdAttrType, fdAttrValue) " +
						"VALUES (@u,@n,@t,@v) ON DUPLICATE KEY UPDATE fdAttrValue=@v", c, tx))
					{
						ins.Parameters.AddWithValue("@u", userNum);
						ins.Parameters.AddWithValue("@n", result);
						ins.Parameters.AddWithValue("@t", attr.Key);
						ins.Parameters.AddWithValue("@v", attr.Value);
						ins.ExecuteNonQuery();
					}
				}
				tx.Commit();
			}
			return new TlMixResult { Ok = true, ItemNum = result, Attrs = attrs };
		}

		private static bool SpendCard(MySqlConnection c, MySqlTransaction tx, int userNum, int itemNum, int count)
		{
			if (count < 1)
			{
				return true;
			}
			using (MySqlCommand au = new MySqlCommand(
				"UPDATE tblavatarusercharacter SET fdCount=fdCount-@c WHERE fdUserNum=@u AND fdItemDescNum=@n AND fdCount>=@c", c, tx))
			{
				au.Parameters.AddWithValue("@c", count);
				au.Parameters.AddWithValue("@u", userNum);
				au.Parameters.AddWithValue("@n", itemNum);
				if (au.ExecuteNonQuery() != 1)
				{
					return false;
				}
			}
			using (MySqlCommand ch = new MySqlCommand(
				"UPDATE tblavataruser m JOIN tblavatarusercharacter o ON o.fdUserNum=m.fdUserNum AND o.fdItemDescNum=m.fdItemDescNum " +
				"SET m.fdCount=o.fdCount WHERE m.fdUserNum=@u AND m.fdItemDescNum=@n", c, tx))
			{
				ch.Parameters.AddWithValue("@u", userNum);
				ch.Parameters.AddWithValue("@n", itemNum);
				ch.ExecuteNonQuery();
			}
			using (MySqlCommand del = new MySqlCommand(
				"DELETE FROM tblavataruser WHERE fdUserNum=@u AND fdItemDescNum=@n AND fdCount<=0", c, tx))
			{
				del.Parameters.AddWithValue("@u", userNum);
				del.Parameters.AddWithValue("@n", itemNum);
				del.ExecuteNonQuery();
			}
			using (MySqlCommand del = new MySqlCommand(
				"DELETE FROM tblavatarusercharacter WHERE fdUserNum=@u AND fdItemDescNum=@n AND fdCount<=0", c, tx))
			{
				del.Parameters.AddWithValue("@u", userNum);
				del.Parameters.AddWithValue("@n", itemNum);
				del.ExecuteNonQuery();
			}
			return true;
		}

		private static int MixGrade()
		{
			int roll = new Random().Next(10001);
			if (roll >= 9900)
			{
				return 100;
			}
			if (roll >= 9500)
			{
				return 200;
			}
			if (roll >= 8500)
			{
				return 300;
			}
			if (roll >= 6000)
			{
				return 400;
			}
			return 500;
		}

		private static int FloatBits(decimal raw)
		{
			return BitConverter.ToInt32(BitConverter.GetBytes((float)raw), 0);
		}

		public TlCatalogueItem FindItem(int itemNum)
		{
			foreach (TlCatalogueItem d in _catalogue)
			{
				if (d.ItemNum == itemNum)
				{
					return d;
				}
			}
			return null;
		}

		/// <summary>
		/// Charge the ticket's cash price, or its TR price, then store the wearable.
		/// A type-3 row such as "ロマンリボンヘア 1日" stores the preceding type-2 item for that many days.
		/// </summary>
		public bool TryBuy(int userNum, int itemNum, out int money, out int cash, out int grantedNum, out int leaseDays)
		{
			money = 0;
			cash = 0;
			TlCatalogueItem ticket = FindItem(itemNum);
			TlCatalogueItem granted = ticket;
			leaseDays = 0;
			if (ticket != null && ticket.LeaseDays > 0 && ticket.GrantItemNum != ticket.ItemNum)
			{
				granted = FindItem(ticket.GrantItemNum) ?? ticket;
				leaseDays = ticket.LeaseDays;
			}
			grantedNum = granted != null ? granted.ItemNum : itemNum;
			int character = granted != null ? granted.FdCharacter : 0;
			int priceCash = ticket != null ? ticket.Cash : 0;
			int priceTr = ticket != null ? ticket.GameMoney : 0;
			int storeDays = leaseDays > 0 ? leaseDays : 30;
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				using (MySqlCommand read = new MySqlCommand(
					"SELECT IFNULL(g.fdGameMoney,0), IFNULL(p.fdCash,0) FROM userinfo u " +
					"LEFT JOIN userinfogame g ON g.fdUserNum=u.fdUserNum " +
					"LEFT JOIN userinfofrompublisher p ON p.fdUserID=u.fdUID WHERE u.fdUserNum=@u", c, tx))
				{
					read.Parameters.AddWithValue("@u", userNum);
					using (MySqlDataReader rd = read.ExecuteReader())
					{
						if (rd.Read())
						{
							money = ToInt(rd, 0);
							cash = ToInt(rd, 1);
						}
					}
				}
				if (priceCash > 0)
				{
					if (cash < priceCash)
					{
						tx.Rollback();
						return false;
					}
					cash -= priceCash;
					using (MySqlCommand pay = new MySqlCommand(
						"UPDATE userinfofrompublisher p JOIN userinfo u ON u.fdUID=p.fdUserID SET p.fdCash=@c WHERE u.fdUserNum=@u", c, tx))
					{
						pay.Parameters.AddWithValue("@c", cash);
						pay.Parameters.AddWithValue("@u", userNum);
						pay.ExecuteNonQuery();
					}
				}
				else if (priceTr > 0)
				{
					if (money < priceTr)
					{
						tx.Rollback();
						return false;
					}
					money -= priceTr;
					using (MySqlCommand pay = new MySqlCommand(
						"UPDATE userinfogame SET fdGameMoney=@m WHERE fdUserNum=@u", c, tx))
					{
						pay.Parameters.AddWithValue("@m", money);
						pay.Parameters.AddWithValue("@u", userNum);
						pay.ExecuteNonQuery();
					}
				}
				StoreOwned(c, tx, userNum, grantedNum, character, storeDays);
				tx.Commit();
				return true;
			}
		}

		public List<KeyValuePair<int, int>> LicenseClears(int userNum, int licenseType)
		{
			List<KeyValuePair<int, int>> rows = new List<KeyValuePair<int, int>>();
			if (userNum <= 0)
			{
				return rows;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdMissionNum, fdAchievedPoint FROM tbluserlicensemissioninfo WHERE fdUserNum=@u AND fdLicenseNum=@t AND fdMissionState=2 ORDER BY fdMissionNum", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				cmd.Parameters.AddWithValue("@t", licenseType);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						int mission = ToInt(rd, 0);
						// The mission list only treats 1 and 2 as a clear. 2 unlocks the next mission.
						rows.Add(new KeyValuePair<int, int>(mission, 2));
					}
				}
			}
			return rows;
		}

		public void SaveLicenseClear(int userNum, int licenseType, int mission, int point)
		{
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"INSERT INTO tbluserlicensemissioninfo (fdUserNum, fdLicenseNum, fdMissionNum, fdMissionState, fdAchievedPoint) " +
				"VALUES (@u, @t, @m, 2, @p) ON DUPLICATE KEY UPDATE fdMissionState=2, fdAchievedPoint=GREATEST(fdAchievedPoint, @p)", c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				cmd.Parameters.AddWithValue("@t", licenseType);
				cmd.Parameters.AddWithValue("@m", mission);
				cmd.Parameters.AddWithValue("@p", point < 0 ? 0 : point);
				cmd.ExecuteNonQuery();
			}
		}

		public List<KeyValuePair<string, int>> TimeAttackRanks(int map)
		{
			List<KeyValuePair<string, int>> rows = new List<KeyValuePair<string, int>>();
			if (map <= 0)
			{
				return rows;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdNickname, fdLapTime FROM tbltimeattack WHERE fdMapNum=@map AND fdLapTime>0 ORDER BY fdLapTime ASC LIMIT 3", c))
			{
				cmd.Parameters.AddWithValue("@map", map);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						string name = rd.IsDBNull(0) ? "" : rd.GetString(0);
						rows.Add(new KeyValuePair<string, int>(name, ToInt(rd, 1)));
					}
				}
			}
			return rows;
		}

		public void SaveTimeAttack(int userNum, int map, int lap, string nickname)
		{
			if (lap <= 0)
			{
				return;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"INSERT INTO tbltimeattack (fdNum, fdMapNum, fdLapTime, fdNickname, fdDateTime) " +
				"SELECT IFNULL(MAX(fdNum),0)+1, @map, @lap, @name, NOW() FROM tbltimeattack", c))
			{
				cmd.Parameters.AddWithValue("@map", map);
				cmd.Parameters.AddWithValue("@lap", lap);
				cmd.Parameters.AddWithValue("@name", nickname ?? "");
				cmd.ExecuteNonQuery();
			}
		}

		public bool TryMiniGameOffer(int id, out int price, out int life)
		{
			price = 0;
			life = 0;
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdMapPrice, fdLife FROM tblminigameinfo WHERE fdIsUse=1 AND (fdMapNum=@id OR fdGameNum=@id) LIMIT 1", c))
			{
				cmd.Parameters.AddWithValue("@id", id);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					if (!rd.Read())
					{
						return false;
					}
					price = ToInt(rd, 0);
					life = ToInt(rd, 1);
					return true;
				}
			}
		}

		public bool TrySpendTr(int userNum, int price, out int money)
		{
			money = 0;
			if (price < 0)
			{
				return false;
			}
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				using (MySqlCommand read = new MySqlCommand(
					"SELECT IFNULL(fdGameMoney,0) FROM userinfogame WHERE fdUserNum=@u", c, tx))
				{
					read.Parameters.AddWithValue("@u", userNum);
					object value = read.ExecuteScalar();
					if (value != null && value != DBNull.Value)
					{
						int.TryParse(Convert.ToString(value), out money);
					}
				}
				if (money < price)
				{
					tx.Rollback();
					return false;
				}
				money -= price;
				using (MySqlCommand pay = new MySqlCommand(
					"UPDATE userinfogame SET fdGameMoney=@m WHERE fdUserNum=@u", c, tx))
				{
					pay.Parameters.AddWithValue("@m", money);
					pay.Parameters.AddWithValue("@u", userNum);
					pay.ExecuteNonQuery();
				}
				tx.Commit();
				return true;
			}
		}

		public int Grant(int userNum, int itemNum)
		{
			TlCatalogueItem ticket = FindItem(itemNum);
			TlCatalogueItem granted = ticket;
			int days = 30;
			if (ticket != null && ticket.LeaseDays > 0 && ticket.GrantItemNum != ticket.ItemNum)
			{
				granted = FindItem(ticket.GrantItemNum) ?? ticket;
				days = ticket.LeaseDays;
			}
			int grantedNum = granted != null ? granted.ItemNum : itemNum;
			int character = granted != null ? granted.FdCharacter : 0;
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				StoreOwned(c, tx, userNum, grantedNum, character, days);
				tx.Commit();
			}
			return grantedNum;
		}

		/// <summary>
		/// A gift of a period ticket is shown as the wearable that accepting it stores.
		/// </summary>
		public int GiftShownItem(int itemNum)
		{
			TlCatalogueItem ticket = FindItem(itemNum);
			if (ticket != null && ticket.LeaseDays > 0 && ticket.GrantItemNum != ticket.ItemNum)
			{
				return ticket.GrantItemNum;
			}
			return itemNum;
		}

		public List<TlGift> Gifts(int userNum, int page, int pageSize)
		{
			List<TlGift> rows = new List<TlGift>();
			if (userNum <= 0)
			{
				return rows;
			}
			int size = pageSize < 1 ? 5 : (pageSize > 20 ? 20 : pageSize);
			int index = page < 1 ? 1 : page;
			int offset = (index - 1) * size;
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"SELECT fdNum, fdSendNickname, fdGiftItemDescNum, fdSendDateTime, IFNULL(fdMemo,'') " +
				"FROM tblgift WHERE fdReceiveUserNum=@u AND (fdExpireDate IS NULL OR fdExpireDate > NOW()) " +
				"ORDER BY fdNum LIMIT " + size + " OFFSET " + offset, c))
			{
				cmd.Parameters.AddWithValue("@u", userNum);
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						rows.Add(ReadGift(rd));
					}
				}
			}
			return rows;
		}

		public int AcceptGift(int userNum, int giftId)
		{
			if (userNum <= 0 || giftId <= 0) return 0;
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				int itemNum;
				using (MySqlCommand read = new MySqlCommand(
					"SELECT fdGiftItemDescNum FROM tblgift WHERE fdNum=@n AND fdReceiveUserNum=@u " +
					"AND (fdExpireDate IS NULL OR fdExpireDate>NOW()) FOR UPDATE", c, tx))
				{
					read.Parameters.AddWithValue("@n", giftId);
					read.Parameters.AddWithValue("@u", userNum);
					object value = read.ExecuteScalar();
					if (value == null || value == DBNull.Value) return 0;
					itemNum = Convert.ToInt32(value);
				}
				TlCatalogueItem ticket = FindItem(itemNum);
				TlCatalogueItem wear = FindItem(GiftShownItem(itemNum)) ?? ticket;
				if (wear == null) return 0;
				int stored = wear.ItemNum;
				int days = stored != itemNum ? ticket.LeaseDays : 30;
				StoreOwned(c, tx, userNum, stored, wear.FdCharacter, days);
				using (MySqlCommand delete = new MySqlCommand(
					"DELETE FROM tblgift WHERE fdNum=@n AND fdReceiveUserNum=@u", c, tx))
				{
					delete.Parameters.AddWithValue("@n", giftId);
					delete.Parameters.AddWithValue("@u", userNum);
					if (delete.ExecuteNonQuery() != 1) return 0;
				}
				tx.Commit();
				return stored;
			}
		}

		private static TlGift ReadGift(MySqlDataReader rd)
		{
			DateTime sent = rd.IsDBNull(3) ? DateTime.Now : rd.GetDateTime(3);
			return new TlGift
			{
				Id = ToInt(rd, 0),
				Sender = rd.IsDBNull(1) ? "" : rd.GetString(1),
				ItemNum = ToInt(rd, 2),
				SentAt = sent,
				Memo = rd.IsDBNull(4) ? "" : rd.GetString(4)
			};
		}

		public void TakeCapsule(int machine, int itemNum)
		{
			List<TlCapsulePrize> rows;
			if (!_capsule.TryGetValue(machine, out rows))
			{
				return;
			}
			int left = -1;
			foreach (TlCapsulePrize prize in rows)
			{
				if (prize.ItemNum == itemNum && prize.Count > 0)
				{
					prize.Count--;
					left = prize.Count;
					break;
				}
			}
			if (left < 0)
			{
				return;
			}
			using (MySqlConnection c = Open())
			using (MySqlCommand cmd = new MySqlCommand(
				"INSERT INTO gamedatacapsulemachineitemcount (fdMachineNum, fdItemNum, fdItemCount) VALUES (@m,@n,@c) " +
				"ON DUPLICATE KEY UPDATE fdItemCount=@c", c))
			{
				cmd.Parameters.AddWithValue("@m", machine);
				cmd.Parameters.AddWithValue("@n", itemNum);
				cmd.Parameters.AddWithValue("@c", left);
				cmd.ExecuteNonQuery();
			}
		}

		// ==================================================================
		// FROZEN v79 -- the single write path for owned items.
		//
		// tblavatarusercharacter is the canonical owners table: LoadItems() reads
		// it on every login, so anything written only to tblavataruser disappears
		// from the room inventory the moment the client relogs. V68 wrote both
		// tables separately, which is how grants could land in one and not the
		// other. This method now writes the canonical row first and copies it into
		// tblavataruser as a mirror, inside the caller's transaction.
		//
		// ★ Never grant by writing tblavataruser alone.
		// ★ Never treat an opcode-260 catalogue read as a grant: that handler runs
		//   during login and quest-condition checks, so granting there would hand
		//   out items on every relog.
		// ==================================================================
		private static void StoreOwned(MySqlConnection c, MySqlTransaction tx, int userNum, int itemNum, int character, int days)
		{
			// The inventory key lacks an auto-increment column, so this upsert also
			// serializes grants for the same owner/item until the mirror is written.
			using (MySqlCommand owned = new MySqlCommand(
				"INSERT INTO tblavatarusercharacter (fdUserNum,fdItemDescNum,fdCharacter,fdCount,fdUsing,fdGotDateTime,fdExpireDateTime) " +
				"VALUES (@u,@n,@ch,1,0,NOW(),DATE_ADD(NOW(), INTERVAL @d DAY)) " +
				"ON DUPLICATE KEY UPDATE fdExpireDateTime=IF(fdExpireDateTime IS NULL AND fdCount>0,NULL,VALUES(fdExpireDateTime)), " +
				"fdCount=fdCount+1", c, tx))
			{
				owned.Parameters.AddWithValue("@u", userNum);
				owned.Parameters.AddWithValue("@n", itemNum);
				owned.Parameters.AddWithValue("@ch", character);
				owned.Parameters.AddWithValue("@d", days);
				owned.ExecuteNonQuery();
			}
			// Synchronize the compatibility table from the canonical ownership row.
			// The mirror has a secondary UNIQUE key on (fdUserNum, fdItemDescNum).
			using (MySqlCommand mirror = new MySqlCommand(
				"INSERT INTO tblavataruser (fdUserNum,fdItemDescNum,fdCharacter,fdCount,fdUsing,fdGotDateTime,fdExpireDateTime) " +
				"SELECT o.fdUserNum,o.fdItemDescNum,o.fdCharacter,o.fdCount,o.fdUsing,o.fdGotDateTime,o.fdExpireDateTime FROM tblavatarusercharacter o " +
				"WHERE o.fdUserNum=@u AND o.fdItemDescNum=@n ON DUPLICATE KEY UPDATE " +
				"fdCharacter=VALUES(fdCharacter),fdCount=VALUES(fdCount),fdUsing=VALUES(fdUsing)," +
				"fdGotDateTime=VALUES(fdGotDateTime),fdExpireDateTime=VALUES(fdExpireDateTime)", c, tx))
			{
				mirror.Parameters.AddWithValue("@u", userNum);
				mirror.Parameters.AddWithValue("@n", itemNum);
				mirror.ExecuteNonQuery();
			}
		}

		public List<KeyValuePair<int, List<KeyValuePair<int, int>>>> UserItemAttrs(int userNum)
		{
			List<KeyValuePair<int, List<KeyValuePair<int, int>>>> items = new List<KeyValuePair<int, List<KeyValuePair<int, int>>>>();
			if (userNum <= 0)
			{
				return items;
			}
			Dictionary<int, Dictionary<int, decimal>> extra = new Dictionary<int, Dictionary<int, decimal>>();
			Dictionary<int, Dictionary<int, decimal>> merged = new Dictionary<int, Dictionary<int, decimal>>();
			using (MySqlConnection c = Open())
			{
				using (MySqlCommand cmd = new MySqlCommand(
					"SELECT fdItemDescNum, fdAttrType, fdAttrValue FROM tblavataruserattr WHERE fdUserNum=@u ORDER BY fdItemDescNum, fdAttrType", c))
				{
					cmd.Parameters.AddWithValue("@u", userNum);
					using (MySqlDataReader rd = cmd.ExecuteReader())
					{
						while (rd.Read())
						{
							PutAttr(extra, rd.GetInt32(0), rd.GetInt32(1), AttrDecimal(rd.GetValue(2)));
						}
					}
				}
				if (extra.Count == 0)
				{
					return items;
				}
				List<int> ids = new List<int>(extra.Keys);
				string list = string.Join(",", ids.ConvertAll(delegate(int n) { return n.ToString(); }).ToArray());
				using (MySqlCommand cmd = new MySqlCommand(
					"SELECT fdItemNum, fdAttr, fdValue FROM tblavataritemdescattr WHERE fdItemNum IN (" + list + ")", c))
				using (MySqlDataReader rd = cmd.ExecuteReader())
				{
					while (rd.Read())
					{
						PutAttr(merged, rd.GetInt32(0), rd.GetInt32(1), AttrDecimal(rd.GetValue(2)));
					}
				}
			}
			foreach (KeyValuePair<int, Dictionary<int, decimal>> item in extra)
			{
				foreach (KeyValuePair<int, decimal> attr in item.Value)
				{
					decimal baseValue = 0m;
					Dictionary<int, decimal> row;
					if (merged.TryGetValue(item.Key, out row))
					{
						row.TryGetValue(attr.Key, out baseValue);
					}
					PutAttr(merged, item.Key, attr.Key, baseValue + attr.Value);
				}
			}
			foreach (KeyValuePair<int, Dictionary<int, decimal>> item in merged)
			{
				List<KeyValuePair<int, int>> attrs = new List<KeyValuePair<int, int>>();
				foreach (KeyValuePair<int, decimal> attr in item.Value)
				{
					attrs.Add(new KeyValuePair<int, int>(attr.Key, FloatBits(attr.Value)));
				}
				items.Add(new KeyValuePair<int, List<KeyValuePair<int, int>>>(item.Key, attrs));
			}
			return items;
		}

		private static decimal AttrDecimal(object raw)
		{
			decimal value;
			if (decimal.TryParse(Convert.ToString(raw), out value))
			{
				return value;
			}
			return 0m;
		}

		private static void PutAttr(Dictionary<int, Dictionary<int, decimal>> items, int item, int attr, decimal value)
		{
			Dictionary<int, decimal> row;
			if (!items.TryGetValue(item, out row))
			{
				row = new Dictionary<int, decimal>();
				items.Add(item, row);
			}
			row[attr] = value;
		}

		public void SetItemWorn(int userNum, int itemNum, bool worn)
		{
			using (MySqlConnection c = Open())
			{
				using (MySqlCommand au = new MySqlCommand(
					"UPDATE tblavataruser SET fdUsing=@on WHERE fdUserNum=@u AND fdItemDescNum=@n", c))
				{
					au.Parameters.AddWithValue("@on", worn ? 1 : 0);
					au.Parameters.AddWithValue("@u", userNum);
					au.Parameters.AddWithValue("@n", itemNum);
					au.ExecuteNonQuery();
				}
				using (MySqlCommand ii = new MySqlCommand(
					"UPDATE tblavatarusercharacter SET fdUsing=@on WHERE fdUserNum=@u AND fdItemDescNum=@n", c))
				{
					ii.Parameters.AddWithValue("@on", worn ? 1 : 0);
					ii.Parameters.AddWithValue("@u", userNum);
					ii.Parameters.AddWithValue("@n", itemNum);
					ii.ExecuteNonQuery();
				}
			}
		}

		public TlCharacter CreateCharacter(int accountId, string nickname, int modelId, int setNum, List<TlItem> items)
		{
			using (MySqlConnection c = Open())
			using (MySqlTransaction tx = c.BeginTransaction())
			{
				try
				{
					using (MySqlCommand taken = new MySqlCommand(
						"SELECT fdUserNum FROM userinfo WHERE fdNickname=@n AND fdUserNum<>@id LIMIT 1", c, tx))
					{
						taken.Parameters.AddWithValue("@n", nickname);
						taken.Parameters.AddWithValue("@id", accountId);
						object other = taken.ExecuteScalar();
						if (other != null && other != DBNull.Value)
						{
							tx.Rollback();
							return null;
						}
					}
					using (MySqlCommand upd = new MySqlCommand(
						"UPDATE userinfo SET fdNickname=@n WHERE fdUserNum=@id AND (fdNickname IS NULL OR fdNickname='')", c, tx))
					{
						upd.Parameters.AddWithValue("@n", nickname);
						upd.Parameters.AddWithValue("@id", accountId);
						if (upd.ExecuteNonQuery() != 1)
						{
							tx.Rollback();
							return null;
						}
					}
					using (MySqlCommand game = new MySqlCommand(
						"INSERT INTO userinfogame (fdUserNum, fdExp, fdGameMoney, fdAvatarCharacterSettingNum, fdLikeable) VALUES (@id,0,0,@s,0) " +
						"ON DUPLICATE KEY UPDATE fdAvatarCharacterSettingNum=@s", c, tx))
					{
						game.Parameters.AddWithValue("@id", accountId);
						game.Parameters.AddWithValue("@s", setNum);
						game.ExecuteNonQuery();
					}
					foreach (TlItem it in items)
					{
						using (MySqlCommand ii = new MySqlCommand(
							"INSERT INTO tblavatarusercharacter (fdUserNum, fdItemDescNum, fdCharacter, fdCount, fdUsing, fdGotDateTime) VALUES (@u,@n,@ch,1,0,FROM_UNIXTIME(@t))", c, tx))
						{
							ii.Parameters.AddWithValue("@u", accountId);
							ii.Parameters.AddWithValue("@n", it.ItemNum);
							ii.Parameters.AddWithValue("@ch", it.FdCharacter);
							ii.Parameters.AddWithValue("@t", it.AcquiredAt);
							ii.ExecuteNonQuery();
						}
						using (MySqlCommand au = new MySqlCommand(
							"INSERT INTO tblavataruser (fdUserNum, fdItemDescNum, fdCharacter, fdCount, fdUsing, fdGotDateTime) VALUES (@u,@n,@ch,1,0,FROM_UNIXTIME(@t))", c, tx))
						{
							au.Parameters.AddWithValue("@u", accountId);
							au.Parameters.AddWithValue("@n", it.ItemNum);
							au.Parameters.AddWithValue("@ch", it.FdCharacter);
							au.Parameters.AddWithValue("@t", it.AcquiredAt);
							au.ExecuteNonQuery();
						}
					}
					tx.Commit();
					return new TlCharacter
					{
						Id = accountId,
						AccountId = accountId,
						Nickname = nickname,
						ModelId = modelId,
						CreatorSetNum = setNum,
						Items = items
					};
				}
				catch (MySqlException)
				{
					tx.Rollback();
					return null;
				}
			}
		}
	}
}
