using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace TalesLand
{
	/// <summary>
	/// Friend / whisper TCP service. The client connects here after the agent
	/// answers community sub 0 with this host and port (EV-COMM-003).
	/// Top level is login 2, disconnect 4, forward 5, keepalive 6.
	/// </summary>
	public static class TlCommunityHost
	{
		public const int Port = 9502;

		private static readonly object Gate = new object();
		private static readonly Dictionary<string, Client> ByName = new Dictionary<string, Client>(StringComparer.OrdinalIgnoreCase);

		private sealed class Client
		{
			public string Name;
			public NetworkStream Stream;
			public TlLink Link;
		}

		public static void Start()
		{
			TlListen.Serve("TalesLand-Community", IPAddress.Any, Port, Run);
		}

		private static void Run(NetworkStream stream, string remote)
		{
			TlLink link = new TlLink();
			Client mine = new Client { Stream = stream, Link = link };
			byte[] buf = new byte[8192];
			TlFrameDecoder decoder = new TlFrameDecoder();
			TlLog.Info("community connected " + remote);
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
					List<byte[]> frames = decoder.Push(chunk, out fatal);
					if (fatal != null)
					{
						TlLog.Warn("community framing " + fatal);
						return;
					}
					foreach (byte[] payload in frames)
					{
						int op;
						int size;
						if (!TlOpcode.TryRead(payload, 0, out op, out size))
						{
							continue;
						}
						TlLog.Info("COMMWIRE op=" + op + " len=" + payload.Length
							+ " hex=" + HexOf(payload, 0, 64));
						Handle(mine, op, new TlReader(payload, size));
					}
				}
			}
			finally
			{
				lock (Gate)
				{
					Client current;
					if (mine.Name != null && ByName.TryGetValue(mine.Name, out current) && current == mine)
					{
						ByName.Remove(mine.Name);
					}
				}
				TlLog.Info("community closed " + (mine.Name ?? remote));
			}
		}

		private static string HexOf(byte[] buf, int off, int max)
		{
			int n = buf.Length - off;
			if (n > max)
			{
				n = max;
			}
			if (n <= 0)
			{
				return "";
			}
			System.Text.StringBuilder sb = new System.Text.StringBuilder(n * 3);
			for (int i = 0; i < n; i++)
			{
				if (i > 0)
				{
					sb.Append('-');
				}
				sb.Append(buf[off + i].ToString("X2"));
			}
			return sb.ToString();
		}

		/// <summary>
		/// Community strings are u32 byte-length + Big5 bytes. The client sends
		/// login as 04 00 00 00 "test"; reading an i16 first produced the name
		/// "\0\0te", which then registered the wrong whisper key.
		/// </summary>
		private static string ReadName(TlReader reader)
		{
			int save = reader.Position;
			try
			{
				string s = reader.Ansi().Trim();
				if (s.Length > 0)
				{
					return s;
				}
			}
			catch (EndOfStreamException)
			{
			}
			reader.Position = save;
			try
			{
				return reader.String().Trim();
			}
			catch (EndOfStreamException)
			{
				return "";
			}
		}

		private static void Handle(Client mine, int op, TlReader reader)
		{
			if (op == 2)
			{
				string name = ReadName(reader);
				if (name.Length == 0)
				{
					TlLog.Info("community login empty");
					return;
				}
				lock (Gate)
				{
					mine.Name = name;
					ByName[name] = mine;
				}
				TlLog.Info("community login " + name);
				return;
			}
			if (op == 4)
			{
				lock (Gate)
				{
					Client current;
					if (mine.Name != null && ByName.TryGetValue(mine.Name, out current) && current == mine)
					{
						ByName.Remove(mine.Name);
					}
				}
				return;
			}
			if (op == 6)
			{
				return;
			}
			if (op == 5)
			{
				Forward(mine, reader);
				return;
			}
			TlLog.Info("community opcode " + op + " bytes=" + reader.Remaining);
		}

		private static void Forward(Client mine, TlReader reader)
		{
			if (mine.Name == null || reader.Remaining < 4)
			{
				return;
			}
			string target = reader.String();
			if (reader.Remaining < 4)
			{
				TlLog.Info("community forward short to " + target);
				return;
			}
			int outer = reader.U16();
			int nested = reader.U16();
			if (outer != nested || outer < 3 || reader.Remaining < outer - 2)
			{
				TlLog.Info("community forward bad frame to " + target + " " + outer + "/" + nested);
				return;
			}
			byte[] inner = reader.Bytes(outer - 2);
			// FROZEN v112 -- inner 是完整 community 帧，接收端按 0x9495E0 分发器
			//   处理。sub 30（0x94A911 → 树 vtbl+0xA1C）是「好友申请通知」，
			//   弹接受/拒绝框。客户端登录后会经 0x91A5C0 "send onlineme" 自动
			//   向好友直发这种 9/10 字节帧（日志 bytes 9 = sub30 + Ansi("test")），
			//   对方明明已经是好友却每次登录弹一次邀请 —— BUG「重复好友邀请」。
			//   好友申请在这台服务器只走 9153 的 sub2（双向落库），客户端间的
			//   sub30 一律丢弃。其余 sub 照旧转发并记录，便于后续排查。
			int innerSub = inner.Length > 0 ? inner[0] : -1;
			if (innerSub == 30)
			{
				TlLog.Info("community forward " + mine.Name + " -> " + target
					+ " dropped fake invite (sub30, " + inner.Length + " bytes)");
				return;
			}
			Client dest;
			lock (Gate)
			{
				if (!ByName.TryGetValue(target, out dest) || dest.Stream == null)
				{
					dest = null;
				}
			}
			if (dest == null)
			{
				TlLog.Info("community forward " + mine.Name + " -> " + target + " offline");
				return;
			}
			int framed = inner.Length + 2;
			TlWriter w = new TlWriter(5);
			w.String(mine.Name).U16(framed).U16(framed).Bytes(inner);
			lock (Gate)
			{
				byte[] frame = dest.Link.Wrap(w.Payload());
				dest.Stream.Write(frame, 0, frame.Length);
			}
			TlLog.Info("community forward " + mine.Name + " -> " + target + " bytes "
				+ inner.Length + " sub=" + innerSub);
		}
	}
}
