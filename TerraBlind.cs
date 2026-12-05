using Terraria.ModLoader;

namespace TerraBlind
{
	public class TerraBlind : Mod
	{
		public override void HandlePacket(System.IO.BinaryReader reader, int whoAmI)
			=> AgentNetwork.Receive(reader, whoAmI);
		public static ModKeybind ToggleMazeNav;
		public static ModKeybind ToggleRecedingNav;
		public static ModKeybind ShowHellLine;
		public static ModKeybind PreviewDescent;
		public static ModKeybind ShowHouseSite;
		public static ModKeybind TestBridge;
		public static ModKeybind TestRoom;
		public static ModKeybind TestPlatDown;
		public static ModKeybind BuildHellBridge;
		public static ModKeybind TestReachWork;
		public static ModKeybind ShowMinima;
		public static ModKeybind ToggleManual;

		public override void Load()
		{
			ModKeybind DeveloperKey(string name) => KeybindLoader.RegisterKeybind(this, name, "None");
			ToggleMazeNav = DeveloperKey(nameof(ToggleMazeNav));
			ToggleRecedingNav = DeveloperKey(nameof(ToggleRecedingNav));
			ShowHellLine = DeveloperKey(nameof(ShowHellLine));
			PreviewDescent = DeveloperKey(nameof(PreviewDescent));
			ShowHouseSite = DeveloperKey(nameof(ShowHouseSite));
			TestBridge = DeveloperKey(nameof(TestBridge));
			TestRoom = DeveloperKey(nameof(TestRoom));
			TestPlatDown = DeveloperKey(nameof(TestPlatDown));
			BuildHellBridge = DeveloperKey(nameof(BuildHellBridge));
			TestReachWork = DeveloperKey(nameof(TestReachWork));
			ShowMinima = DeveloperKey(nameof(ShowMinima));
			ToggleManual = KeybindLoader.RegisterKeybind(this, "ToggleManual", "P");
		}

		public override void Unload()
		{
			ToggleMazeNav = null;
			ToggleRecedingNav = null;
			ShowHellLine = null;
			PreviewDescent = null;
			ShowHouseSite = null;
			TestBridge = null;
			TestRoom = null;
			TestPlatDown = null;
			BuildHellBridge = null;
			TestReachWork = null;
			ShowMinima = null;
			ToggleManual = null;
		}
	}
}
