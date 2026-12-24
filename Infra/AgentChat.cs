using System.Collections.Concurrent;
using System.Text;
using Terraria;
using Terraria.Chat.Commands;
using Terraria.ModLoader;
using Terraria.GameContent;

namespace TerraBlind
{
	public class AgentChatCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "tb";
		public override string Description => "Give the TerraBlind agent an instruction";
		public override string Usage => "/tb [#bot_id] <instruction>";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			if (args.Length > 1 && args[0].StartsWith('#') && int.TryParse(args[0][1..], out int slot))
			{
				var bot = HostedBot.GetPlayer(slot);
				if (bot == null) { caller.Reply($"Bot #{slot} is unavailable."); return; }
				AgentChat.SubmitLocal(string.Join(" ", args, 1, args.Length - 1), bot);
				return;
			}
			string text = string.Join(" ", args);
			if (string.IsNullOrWhiteSpace(text)) { caller.Reply(Usage); return; }
			AgentChat.SubmitLocal(text);
		}
	}

	public partial class AgentChat : ModSystem
	{
		public static readonly ConcurrentQueue<string> Instructions = new();
		static readonly ConcurrentQueue<(string text, bool bot, Player sender)> _say = new();

		public override void Load() => On_SayChatCommand.ProcessIncomingMessage += OnSay;
		public override void Unload()
		{
			On_SayChatCommand.ProcessIncomingMessage -= OnSay;
			ClearGroups();
		}

		static void OnSay(On_SayChatCommand.orig_ProcessIncomingMessage orig, SayChatCommand self, string text, byte clientId)
		{
			orig(self, text, clientId);
			if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer || Main.gameMenu || clientId != Main.myPlayer
				|| !Config.I.AgentEnabled || string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('/')) return;
			if (HostedBot.Count > 0) AgentPanel.PlayerSpeech(text);
			SubmitGroup(text);
		}

		// bot=true 是脚本硬编的进度播报,false 是 LLM 自己写的话。颜色分开,不然分不清哪句是"想"出来的
		public static void Say(string text, bool bot = false, bool attention = false)
			=> _say.Enqueue((text, bot, HostedAgentContext.Actor));

		internal static void SubmitLocal(string text) => SubmitLocal(text, AgentPanel.ChatRecipient);

		internal static void SubmitLocal(string text, Player target, bool echo = true)
		{
			DiagLog.Write($"[agent] instruction: {text}");
			if (Config.I.AgentEnabled)
			{
				AgentPanel.Record(target?.whoAmI ?? -1, true, text);
				if (echo)
				{
					AgentPanel.PlayerSpeech(text);
					Display($"<{Main.LocalPlayer.name} → {target?.name ?? "TB"}> {text}", 120, 200, 255);
				}
				NativeAgent.Submit(target, AgentPanel.DescribeItemLinks(text));
				return;
			}
			Display($"<you → TB> {text}", 120, 200, 255);
			Instructions.Enqueue(text);
			HttpServerSystem.PushEvent("instruction", "{\"text\":\"" + HttpServerSystem.JsonEscPublic(text) + "\"}");
		}

		public static void Display(string text, byte r = 255, byte g = 255, byte b = 255)
		{
			int width = System.Math.Max(100, System.Math.Min(700, (int)(Main.screenWidth / Main.UIScale) - 40));
			var lines = Utils.WordwrapString(text, FontAssets.MouseText.Value, width, text.Length + 1, out _);
			foreach (string line in lines)
				if (line != null) Main.NewText(line, r, g, b);
		}

		internal static string DisplayText(string text)
		{
			var font = FontAssets.MouseText.Value;
			StringBuilder clean = null;
			for (int i = 0; i < text.Length; i++)
			{
				char c = text[i];
				if (c == '\n' || font.IsCharacterSupported(c))
				{
					clean?.Append(c);
					continue;
				}
				clean ??= new StringBuilder(text.Length).Append(text, 0, i);
				switch (c)
				{
					case '‘' or '’': clean.Append('\''); break;
					case '“' or '”': clean.Append('"'); break;
					case '–' or '—': clean.Append('-'); break;
					case '…': clean.Append("..."); break;
					case '\t': clean.Append(' '); break;
					default:
						if (char.IsLetterOrDigit(c)) clean.Append('?');
						break;
				}
			}
			if (clean == null) return text;
			string result = clean.ToString().Trim();
			return result.Length == 0 ? "..." : result;
		}

		internal static void DisplayAttention(int sender, string text)
		{
			if (string.IsNullOrWhiteSpace(text)) return;
			string name = sender >= 0 && sender < Main.maxPlayers ? Main.player[sender]?.name : null;
			Display($"<{(string.IsNullOrWhiteSpace(name) ? "TB" : name)}> {DisplayText(text)}", 255, 220, 140);
		}

		public override void PostUpdateEverything()
		{
			DeliverGroups();
			while (_say.TryDequeue(out var t))
			{
				int sender = t.sender?.whoAmI ?? -1;
				if (t.sender != null && HostedBot.GetPlayer(sender) != t.sender) continue;
				if (AgentNetwork.RelayAgentReply(t.text, !t.bot)) continue;
				if (Config.I.AgentEnabled && !t.bot && t.sender != null)
					AgentPanel.SpeechComplete(t.sender, t.text);
				else if (Config.I.AgentEnabled)
				{
					AgentPanel.Record(sender, false, t.text, conversation: !t.bot);
					if (!t.bot) DisplayAttention(sender, t.text);
				}
				else if (t.bot) Display($"<TB> {t.text}", 140, 170, 200);
				else Display($"<TB> {DisplayText(t.text)}", 90, 230, 120);
			}
		}

		public override void OnWorldUnload()
		{
			ClearGroups();
			while (_say.TryDequeue(out _)) { }
			while (Instructions.TryDequeue(out _)) { }
		}
	}
}
