using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>
/// Books deleted from the library: kept in archived.json by id, hidden from the library, search, the widget and Siri,
/// the listening log and every export, and listed only in the Archive (behind Face ID), where they can be restored.
/// Audible's own library is not changed; listening places are kept, so a restored book carries on where it was.
/// </summary>
public class ArchivedBooks(string dataDirectory)
{
	private readonly string path = Path.Combine(dataDirectory, "archived.json");
	private readonly Lock locker = new();
	private HashSet<string>? ids;

	private HashSet<string> Ids
	{
		get
		{
			if (ids is not null)
				return ids;
			try
			{
				ids = File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), ArchiveJsonContext.Default.ListString)?.ToHashSet() ?? [] : [];
			}
			catch (Exception ex) when (ex is IOException or JsonException)
			{
				Console.WriteLine($"Archived books could not be read: {ex.Message}");
				ids = [];
			}
			return ids;
		}
	}

	public bool Contains(string id)
	{
		lock (locker)
			return Ids.Contains(id);
	}

	public void Add(string id)
	{
		lock (locker)
			if (Ids.Add(id))
				Save();
	}

	public void Remove(string id)
	{
		lock (locker)
			if (Ids.Remove(id))
				Save();
	}

	private void Save()
	{
		var temp = path + ".tmp";
		File.WriteAllText(temp, JsonSerializer.Serialize(Ids.ToList(), ArchiveJsonContext.Default.ListString));
		File.Move(temp, path, overwrite: true);
	}
}

/// <summary>Asks the phone's owner to confirm who they are: Face ID, Touch ID or the passcode.</summary>
public interface IDeviceOwnerCheck
{
	Task<bool> ConfirmAsync(string reason);
}

public static class DeviceOwnerCheck
{
	/// <summary>Set by the platform head. Null where there is none: the Archive then stays shut.</summary>
	public static IDeviceOwnerCheck? Platform { get; set; }
}

[JsonSerializable(typeof(List<string>))]
internal partial class ArchiveJsonContext : JsonSerializerContext;
