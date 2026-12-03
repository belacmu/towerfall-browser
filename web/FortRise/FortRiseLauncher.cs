using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Xna.Framework;

namespace TowerFallBrowser;

// Starts TowerFall under FortRise, the way FortLauncher's FortRiseHandler.Run plus the patched
// TFGame.Main do on desktop, minus the blocking Game.Run(): the host ticks the returned game.
public static class FortRiseLauncher
{
	private static int shownPercent = -1;

	// The page shows patching's progress from these lines (and leaves them out of the console).
	public static void ReportPatchProgress(double fraction)
	{
		int percent = (int)(fraction * 100);
		if (percent == shownPercent) return;
		shownPercent = percent;
		Console.WriteLine($"[progress] patch {percent}");
	}

	public static Game Start(string exePath, string fortriseDir, string fortriseVersion, bool noIntro, ILoggerFactory loggers)
	{
		ILogger log = loggers.CreateLogger("FortRise");
		string patchFile = FortRisePatcher.EnsurePatched(exePath, fortriseDir, fortriseVersion, loggers, ReportPatchProgress);

		// FortRiseHandler.LoadAssembly: dependencies not in the app resolve from the FortRise folder.
		AssemblyLoadContext.Default.Resolving += (context, name) =>
		{
			string path = Path.Combine(fortriseDir, name.Name + ".dll");
			return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
		};
		// Loaded from a path (not bytes) because RiseCore finds its folder via Assembly.Location.
		Assembly game;
		try
		{
			game = Assembly.LoadFrom(patchFile);
		}
		catch (BadImageFormatException e)
		{
			// A damaged cached patch would otherwise fail every start: patch again, once.
			log.LogWarning("TowerFall.Patch.dll didn't load ({Error}); patching again.", e.Message);
			shownPercent = -1;
			patchFile = FortRisePatcher.EnsurePatched(exePath, fortriseDir, fortriseVersion, loggers, ReportPatchProgress, force: true);
			game = Assembly.LoadFrom(patchFile);
		}
		Directory.SetCurrentDirectory(Path.GetDirectoryName(exePath));
		KeepSavesInFortRiseFolder(game, fortriseDir, log);
		NoLevelWatcher(game, log);
		NoModsWatcher(game, log);
		RayFixPostfixOnlyWhenNeeded(log);

		// The patched TFGame.Main, up to `new TFGame(noIntro).Run()`.
		CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
		CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
		Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
		Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;

		Type riseCore = game.GetType("FortRise.RiseCore", throwOnError: true);
		Type semVer = game.GetType("FortRise.SemanticVersion", throwOnError: true);
		object version = Activator.CreateInstance(semVer, fortriseVersion);
		riseCore.GetProperty("FortRiseVersion", BindingFlags.Public | BindingFlags.Static).SetValue(null, version);
		Call(riseCore, "LauncherPipe", log, loggers);
		Call(riseCore, "Start");
		Call(riseCore, "ParseArgs", (object)Array.Empty<string>());
		// TryInit (Steam) is skipped: our Steamworks.NET stand-in would refuse, and Steam is never
		// "running" in the browser anyway. The SELinux execheap probe only runs on Linux.

		Type tfGame = game.GetType("TowerFall.TFGame", throwOnError: true);
		log.LogInformation("Running the game!");
		return (Game)Activator.CreateInstance(tfGame, new object[] { noIntro });
	}

	// FortRise keeps every mod's settings and save data in Saves/ under ModIO.GetRootPath(), the app's
	// base directory: the game folder on desktop, but "/" here, an in-memory folder that a reload
	// empties (so TF.EX's input delay, TF.Replay's options etc. reset every visit). It's pointed at the
	// FortRise folder instead, in OPFS next to Mods/, before RiseCore.Start loads the mods' settings.
	// FortRise uses GetRootPath for nothing else.
	private static string savesRoot;

	private static void KeepSavesInFortRiseFolder(Assembly game, string fortriseDir, ILogger log)
	{
		MethodInfo getRootPath = game.GetType("FortRise.ModIO")?.GetMethod("GetRootPath", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
		if (getRootPath == null)
		{
			log.LogWarning("FortRise.ModIO.GetRootPath not found; mod settings won't be kept between visits.");
			return;
		}
		savesRoot = fortriseDir.TrimEnd('/') + "/";
		new HarmonyLib.Harmony("TowerFallBrowser.FortRiseSaves").Patch(getRootPath,
			prefix: new HarmonyLib.HarmonyMethod(typeof(FortRiseLauncher).GetMethod(nameof(RootPath), BindingFlags.NonPublic | BindingFlags.Static)));
	}

	private static bool RootPath(ref string __result)
	{
		__result = savesRoot;
		return false;
	}

	// FortRise's Level.InitializeModdedLevel ends by watching a mod level's folder for edits (hot reload while making
	// towers), and FileSystemWatcher throws PlatformNotSupportedException in the browser: every level of a mod tower
	// (WiderSet's wide towers, any tower pack) stopped the game. Nothing in that method runs after the watcher, and
	// Level.End only disposes it when it's there, so the exception is dropped: mod towers play, without hot reload.
	private static void NoLevelWatcher(Assembly game, ILogger log)
	{
		MethodInfo modded = game.GetType("TowerFall.Level")?.GetMethod("InitializeModdedLevel", BindingFlags.NonPublic | BindingFlags.Instance);
		if (modded == null)
		{
			log.LogWarning("FortRise's Level.InitializeModdedLevel not found; mod towers may not load.");
			return;
		}
		new HarmonyLib.Harmony("TowerFallBrowser.NoLevelWatcher").Patch(modded,
			finalizer: new HarmonyLib.HarmonyMethod(typeof(FortRiseLauncher).GetMethod(nameof(DropWatcherException), BindingFlags.NonPublic | BindingFlags.Static)));
	}

	private static Exception DropWatcherException(Exception __exception) => __exception is PlatformNotSupportedException ? null : __exception;

	// FortRise 5.5.0-beta.7 watches the mods folder from the first main-menu frame (TFGame.MainMenuLoadWait ->
	// ModuleManager.WatchForNewMods) to load a mod dropped in while the game runs. FileSystemWatcher throws
	// PlatformNotSupportedException in the browser, which stopped the game at the main menu; the page's mods are
	// installed before the game starts (OPFS), so there is nothing to watch: the method is skipped.
	private static void NoModsWatcher(Assembly game, ILogger log)
	{
		MethodInfo watch = game.GetType("FortRise.ModuleManager")?.GetMethod("WatchForNewMods", BindingFlags.NonPublic | BindingFlags.Instance);
		if (watch == null)
		{
			log.LogWarning("FortRise's ModuleManager.WatchForNewMods not found; nothing to skip.");
			return;
		}
		new HarmonyLib.Harmony("TowerFallBrowser.NoModsWatcher").Patch(watch,
			prefix: new HarmonyLib.HarmonyMethod(typeof(FortRiseLauncher).GetMethod(nameof(SkipOriginal), BindingFlags.NonPublic | BindingFlags.Static)));
	}

	private static bool SkipOriginal() => false;

	// TF.EX 0.33.0's FortRiseFixAsymmetricalRayGridCheckPatch: during a session every Grid.Collide(from, to) result is replaced by
	// Collide_Original, a Harmony reverse patch (a copy of the game's method), to undo FortRise.Bugfixes' ray fix. In the browser that
	// copy doesn't answer like the method itself: arrows hit walls differently from the Switch and the PC (smoke lobby desynced at an
	// arrow's flight, 2026-12-03; in sync with the postfix skipped). The fix only changes the result while the player has Bugfixes'
	// "Fix Asymmetrical Ray Grid Check" on (its prefix lets the game's method run otherwise), so the postfix runs only then: the
	// result stays the game's own, as TF.EX wants, without the copy in the usual case.
	private static Func<bool> rayFixOn;
	private static void RayFixPostfixOnlyWhenNeeded(ILogger log)
	{
		AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
		{
			Type t = null;
			try { t = e.LoadedAssembly.GetType("TF.EX.Patchs.FortRiseSpecifics.FortRiseFixAsymmetricalRayGridCheckPatch"); } catch { }
			if (t == null) return;
			MethodInfo post = t.GetMethod("Collide_Postfix", BindingFlags.Public | BindingFlags.Static);
			if (post == null)
			{
				log.LogWarning("TF.EX's FortRiseFixAsymmetricalRayGridCheckPatch.Collide_Postfix not found; Grid.Collide left as TF.EX patches it.");
				return;
			}
			new HarmonyLib.Harmony("TowerFallBrowser.RayFixPostfix").Patch(post,
				prefix: new HarmonyLib.HarmonyMethod(typeof(FortRiseLauncher).GetMethod(nameof(RayFixPostfixNeeded), BindingFlags.NonPublic | BindingFlags.Static)));
			log.LogInformation("TF.EX's Grid.Collide postfix runs only with FortRise.Bugfixes' ray fix on.");
		};
	}

	private static bool RayFixPostfixNeeded()
	{
		if (rayFixOn == null)
		{
			Type module = null;
			foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
			{
				module = a.GetType("FortRise.Bugfixes.BugfixesModule");
				if (module != null) break;
			}
			PropertyInfo settings = module?.GetProperty("Settings", BindingFlags.Public | BindingFlags.Static);
			PropertyInfo fix = settings?.PropertyType.GetProperty("AsymmetricalRayGridCheckFix");
			if (settings == null || fix == null) return false;   // no Bugfixes (yet): the game's method ran
			object current;
			try { current = settings.GetValue(null); } catch (TargetInvocationException) { return false; }   // the module not made yet
			if (current == null) return false;
			rayFixOn = () => (bool)fix.GetValue(current);
		}
		return rayFixOn();
	}

	private static void Call(Type type, string method, params object[] args)
	{
		MethodInfo m = type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
			?? throw new MissingMethodException(type.FullName, method);
		try
		{
			m.Invoke(null, args);
		}
		catch (TargetInvocationException e) when (e.InnerException != null)
		{
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
		}
	}
}
