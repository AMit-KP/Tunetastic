using System.IO.Pipes;

namespace Tunetastic;

/// <summary>
/// Provides the entry point configuration for the application startup process.
/// </summary>
public static class Startup
{
	/// <summary>
	/// The main entry point for the Tunetastic application that enforces single instance behavior
	/// for the GUI, or runs a CLI command (<c>tunetastic playlist add ...</c>) and exits.
	/// </summary>
	/// <param name="args">Command-line arguments passed to the application.</param>
	/// <remarks>
	/// CLI arguments are handled first by <see cref="CliRunner.TryRun"/>: the command runs against
	/// the shared database in this process (no GUI starts) and the exit code is set for scripting.
	/// Otherwise a mutex prevents multiple GUI instances from running simultaneously.
	/// If an existing instance is detected, it attempts to communicate with it via a named pipe
	/// by sending a PING message before terminating the current instance.
	/// If no existing instance is found, it proceeds to start a new application instance.
	/// </remarks>
	[STAThread]
	static void Main(string[] args)
	{
		bool isContextMenuAddLibrary = args.Length >= 2 && string.Equals(args[0], "--add-library", StringComparison.OrdinalIgnoreCase);

		if (TryParseContextMenuArgs(args, out string preCheckAction, out string[] preCheckPaths) && preCheckAction == "PLAYLIST_PICK")
		{
			PlaylistPickerPopup.CaptureCursorPos();
			App.PendingPlaylistPickerPaths = preCheckPaths;
			Application.Start(p => new App());
			return;
		}

		if (!isContextMenuAddLibrary && CliRunner.TryRun(args))
			return;

		bool createdNew;
		using var mutex = new Mutex(true, "Tunetastic.Mutex", out createdNew);

		if (!createdNew)
		{
			string message = TryParseContextMenuArgs(args, out string action, out string[] paths)
				? (paths.Length > 0 ? $"{action}|{string.Join('|', paths)}" : action)
				: "PING";

			// Retry briefly in case the first instance owns the mutex but is still opening the pipe server.
			for (int attempt = 0; attempt < 15; attempt++)
			{
				try
				{
					using var client = new NamedPipeClientStream(".", "Tunetastic.InstancePing", PipeDirection.Out);
					client.Connect(200);
					using var writer = new StreamWriter(client) { AutoFlush = true };
					writer.WriteLine(message);
					break;
				}
				catch
				{
					Thread.Sleep(50);
				}
			}
			return;
		}

		if (isContextMenuAddLibrary)
		{
			CliRunner.TryRun(args);
			return;
		}

		if (TryParseContextMenuArgs(args, out string coldAction, out string[] coldPaths))
			App.EnqueueExternalActivation(coldAction, coldPaths);

		App.StartInstanceListener();
		Application.Start(p => new App());
	}

	private static bool TryParseContextMenuArgs(string[] args, out string action, out string[] paths)
	{
		action = string.Empty;
		paths = [];
		if (args.Length == 0)
			return false;

		string flag = args[0];
		if (string.Equals(flag, "--open", StringComparison.OrdinalIgnoreCase))
		{
			action = "OPEN";
			return true;
		}

		if (args.Length < 2)
			return false;

		action = flag.ToLowerInvariant() switch
		{
			"--play" => "PLAY",
			"--queue" => "QUEUE",
			"--playlist-pick" => "PLAYLIST_PICK",
			"--add-library" => "ADD_LIBRARY",
			_ => string.Empty
		};

		if (string.IsNullOrEmpty(action))
			return false;

		paths = args.Skip(1)
			.SelectMany(a => a.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			.Select(p => p.Trim('"'))
			.Where(p => !string.IsNullOrWhiteSpace(p))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		return true;
	}
}
