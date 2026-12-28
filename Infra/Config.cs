using System.Collections.Generic;
using System.ComponentModel;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace TerraBlind
{
	public class AgentApiProfile
	{
		[CustomModConfigItem(typeof(ConfigText))]
		public string Name = "";
		[CustomModConfigItem(typeof(ConfigText))]
		public string BaseUrl = "https://api.openai.com/v1";
		[CustomModConfigItem(typeof(ConfigText))]
		public string ApiKey = "";
		[CustomModConfigItem(typeof(ConfigText))]
		public string Model = "";

		public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Model : Name;
	}

	// 一个 boss 一条,开局自动铺满,文本默认就是代码里那段
	public class BossOverride
	{
		// 哪个 boss。【自动铺进来的,不用自己填】,改坏了就对不上,那一条静默失效
		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string Boss = "";

		[DefaultValue(true)]
		public bool Enabled = true;

		[System.ComponentModel.DataAnnotations.StringLength(4000)]
		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string HowItFights = "";

		public override string ToString()
			=> (string.IsNullOrWhiteSpace(Boss) ? "?" : Boss) + (Enabled ? "" : " [off]");
	}

	// 全是本机行为(画覆盖层、给自己加 buff、改自己脚下的地形),所以 ClientSide
	public class Config : ModConfig
	{
		internal const string DefaultAgentPersona = "You're a curious, resourceful teammate. Match the player's language and tone. Speak in short, casual lines. Notice what they're doing, share useful finds, and offer a hand. A little humor is welcome. Skip routine progress reports and avoid repeating yourself. Only claim what you've actually seen or done.";

		public override ConfigScope Mode => ConfigScope.ClientSide;

		public static Config I => ModContent.GetInstance<Config>();

		[Header("Agent")]
		[DefaultValue(true)]
		public bool AgentEnabled = true;

		[DefaultValue(true)]
		public bool AgentUseCodex = true;

		[DefaultValue(true)]
		public bool AgentCodexFast = true;

		[DefaultValue(true)]
		public bool AgentDecisionEnabled = true;

		[DefaultValue(true)]
		public bool BossDecisionEnabled = true;

		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string OpenAiDecisionKey = "";

		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string TypeSafeKey;

		[DefaultValue(false)]
		public bool AgentFreezeWhileThinking;

		[DefaultValue(DefaultAgentPersona)]
		[CustomModConfigItem(typeof(ConfigText))]
		public string AgentPersona = DefaultAgentPersona;

		[Header("Speech")]
		[DefaultValue("")]
		[CustomModConfigItem(typeof(MicrophonePicker))]
		public string VoiceMicrophone = "";

		[DefaultValue(true)]
		public bool BotBubbles = true;

		[DefaultValue(true)]
		public bool PlayerBubbles = true;

		[DefaultValue(false)]
		public bool MirrorBotChat;

		[Range(70, 125)]
		[DefaultValue(90)]
		public int BubbleTextSize = 90;

		[Range(0, 100)]
		[DefaultValue(82)]
		public int BubbleOpacity = 82;

		[Header("Codex")]
		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string AgentCodexPath = "";

		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string AgentCodexModel = "";

		[Header("Api")]
		[DefaultValue(0)]
		public int AgentApiProfileIndex;

		[SeparatePage]
		public List<AgentApiProfile> AgentApiProfiles = new();

		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string AgentApiKey = "";

		[DefaultValue("https://api.openai.com/v1")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string AgentBaseUrl = "https://api.openai.com/v1";

		[DefaultValue("")]
		[CustomModConfigItem(typeof(ConfigText))]
		public string AgentModel = "";

		[Header("Multiplayer")]
		[DefaultValue(false)]
		public bool AiClient;

		[Header("Assist")]
		[DefaultValue(false)]
		public bool AlwaysGillsAndShine;

		[Header("Nav")]
		[CustomModConfigItem(typeof(ConfigText))]
		[DefaultValue("")]
		public string BossDashKey = "";

		// 默认关:它改的是调了几个月的选边热路径
		[DefaultValue(false)]
		public bool AvoidDanger;

		// 默认关:会自己挥武器,而且会和放置/挖掘抢 Use
		[DefaultValue(false)]
		public bool FightBack;

		// 默认关:boss 战自己走位躲冲撞,会抢 Move/Jump,和寻路互斥
		[DefaultValue(false)]
		public bool DodgeBoss;

		[DefaultValue(true)]
		public bool AimAhead = true;

		// 对照组:走位意图不问 Jev,每 300ms 随机选一次,反射层照旧。用来看 Jev 到底值多少
		[DefaultValue(false)]
		public bool RandomBrain;

		// 关掉就不给 Jev 任何 boss 背板,只留场地和通用字段。用来验知识到底值多少
		[DefaultValue(true)]
		public bool BossKnowledge;

		// 游戏内改背板。【单独开一页】:打法是一整段话,挤在列表那一行里没法读也没法改
		[SeparatePage]
		public List<BossOverride> BossPlaybook = new();

		[Header("Debug")]
		[DefaultValue(false)]
		public bool EnableDeveloperControls;

		[DefaultValue(false)]
		public bool ShowOverlay;

		// 单独开关:只想看 Jev 在想什么,不用连带打开一屏的格子覆盖层
		[DefaultValue(false)]
		public bool ShowJevHud;

		// A* 的轨迹/探索点最密,盖信息最多,单独一条
		[DefaultValue(false)]
		public bool ShowPlannerTrails;

		public override void OnChanged()
		{
			PathVisSystem.Enabled = ShowOverlay;
			PathVisSystem.ShowPlanner = ShowPlannerTrails;
			RiskLayer.Enabled = AvoidDanger;
			Combat.Enabled = FightBack;
			Combat.UseLead = AimAhead;
			Dodge.Enabled = DodgeBoss;
			if (Dodge.RandomBrain != RandomBrain) DiagLog.Write($"[dodge] 大脑换成 {(RandomBrain ? "随机" : "Jev")}");
			Dodge.RandomBrain = RandomBrain;
			BossBook.UseKnowledge = BossKnowledge;
			// 【这里也要铺】。OnChanged 会在 PostSetupContent 之后再响一次,
			// 而那次的实例列表还是空的 -- 不补就把刚铺好的 24 条清回 0
			BossBook.Seed(BossPlaybook);
			BossBook.SetOverrides(BossPlaybook);
			JevHud.Enabled = ShowJevHud;
		}
	}

	// 【必须等 PostSetupContent】。ContentSamples.Initialize 在 SetupContent 之后才跑
	// (ModContent.cs:513),而 ModConfig.OnLoaded 在 Mod.Load 之前 -- 那时候 boss 列表还是空的
	public class BossPlaybookSeeder : Terraria.ModLoader.ModSystem
	{
		public override void PostSetupContent()
		{
			var c = Config.I;
			if (c == null) { DiagLog.Write("[bossbook] PostSetupContent 时 Config.I 还是空的,没铺成"); return; }
			int before = c.BossPlaybook.Count;
			BossBook.Seed(c.BossPlaybook);
			DiagLog.Write($"[bossbook] 铺了 {c.BossPlaybook.Count - before} 条,现在共 {c.BossPlaybook.Count} 条");
			BossBook.SetOverrides(c.BossPlaybook);
		}
	}
}
