using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using PixelWorldsServer.DataAccess.Models;

namespace PixelWorldsServer.DataAccess;

/// <summary>
/// File based storage (replaces MongoDB). Same public API as before.
///
///   SaveData/Players/{playerId}.json   one file per player (readable / editable)
///   SaveData/Worlds/{WORLDNAME}.json   one file per world
///
/// To reset: stop the server and delete the file (or the whole folder).
/// Serialization goes through the same BSON class maps / custom serializers that were used for MongoDB,
/// the only difference is that the document is written as JSON text instead of being sent to a database.
/// </summary>
public class Database
{
    private static readonly UTF8Encoding m_Utf8 = new(false);

    private static readonly JsonWriterSettings m_PlayerJsonSettings = new()
    {
        OutputMode = JsonOutputMode.RelaxedExtendedJson,
        Indent = true
    };

    // worlds are big (thousands of blocks), so no indentation
    private static readonly JsonWriterSettings m_WorldJsonSettings = new()
    {
        OutputMode = JsonOutputMode.RelaxedExtendedJson,
        Indent = false
    };

    private static readonly Regex m_ReservedFileNames = new("^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.Compiled);

    private readonly ILogger m_Logger;
    private readonly string m_PlayersPath;
    private readonly string m_WorldsPath;

    private readonly object m_PlayersLock = new();
    private readonly Dictionary<string, string> m_PlayerNames = new(StringComparer.OrdinalIgnoreCase); // name -> id
    private readonly ConcurrentDictionary<string, SemaphoreSlim> m_FileLocks = new();

    public Database(ILogger<Database> logger, IOptions<DatabaseSettings> databaseSettings)
    {
        m_Logger = logger;

        var dataPath = Path.GetFullPath(string.IsNullOrWhiteSpace(databaseSettings.Value.DataPath) ? "SaveData" : databaseSettings.Value.DataPath);
        m_PlayersPath = Path.Combine(dataPath, "Players");
        m_WorldsPath = Path.Combine(dataPath, "Worlds");

        Directory.CreateDirectory(m_PlayersPath);
        Directory.CreateDirectory(m_WorldsPath);

        foreach (var file in Directory.EnumerateFiles(m_PlayersPath, "*.json"))
        {
            try
            {
                var player = BsonSerializer.Deserialize<PlayerModel>(File.ReadAllText(file, m_Utf8));
                if (!string.IsNullOrEmpty(player.Name))
                {
                    m_PlayerNames[player.Name] = player.Id;
                }
            }
            catch (Exception ex)
            {
                m_Logger.LogError(ex, "Skipping unreadable player file {}", file);
            }
        }

        m_Logger.LogInformation("Using file storage at {0} ({1} players)", dataPath, m_PlayerNames.Count);
    }

    // ---------------------------------------------------------------- players

    public async Task<PlayerModel> GetPlayerByIdAsync(string id)
    {
        var path = GetPlayerPath(id);
        if (path is null)
        {
            return null!;
        }

        var json = await ReadFileAsync(path).ConfigureAwait(false);
        return json is null ? null! : BsonSerializer.Deserialize<PlayerModel>(json);
    }

    public async Task<PlayerModel> GetPlayerByNameAsync(string name)
    {
        string? id;
        lock (m_PlayersLock)
        {
            if (string.IsNullOrEmpty(name) || !m_PlayerNames.TryGetValue(name, out id))
            {
                return null!;
            }
        }

        return await GetPlayerByIdAsync(id).ConfigureAwait(false);
    }

    public async Task<PlayerModel> CreatePlayerAsync(string ip, string os)
    {
        PlayerModel playerModel = new()
        {
            Id = ObjectId.GenerateNewId().ToString(),
            IP = ip,
            OS = os,
            Skin = 7,
            Gems = 250,
            Level = 1,
            Slots = 20,
            CountryCode = 999,
            CameraZoomValue = 0.25f
        };

        lock (m_PlayersLock)
        {
            playerModel.Name = GenerateSubjectName();
            m_PlayerNames[playerModel.Name] = playerModel.Id;
        }

        await SavePlayerAsync(playerModel).ConfigureAwait(false);
        return playerModel;
    }

    // SUBJECT_ + 7 random uppercase letters (must keep the "SUBJECT_" prefix, rename logic depends on it)
    // must be called inside m_PlayersLock
    private string GenerateSubjectName()
    {
        var suffix = new char[7];
        while (true)
        {
            for (int i = 0; i < suffix.Length; i++)
            {
                suffix[i] = (char)('A' + Random.Shared.Next(26));
            }

            var name = $"SUBJECT_{new string(suffix)}";
            if (!m_PlayerNames.ContainsKey(name))
            {
                return name;
            }
        }
    }

    public async Task UpdatePlayerNameAsync(string id, string name)
    {
        var player = await GetPlayerByIdAsync(id).ConfigureAwait(false);
        if (player is null)
        {
            return;
        }

        lock (m_PlayersLock)
        {
            if (!string.IsNullOrEmpty(player.Name)
                && m_PlayerNames.TryGetValue(player.Name, out var oldId)
                && oldId == player.Id)
            {
                m_PlayerNames.Remove(player.Name);
            }

            m_PlayerNames[name] = player.Id;
        }

        player.Name = name;
        await SavePlayerAsync(player).ConfigureAwait(false);
    }

    public async Task SavePlayerAsync(PlayerModel playerModel)
    {
        var path = GetPlayerPath(playerModel.Id) ?? throw new ArgumentException("Invalid player id", nameof(playerModel));

        if (!string.IsNullOrEmpty(playerModel.Name))
        {
            lock (m_PlayersLock)
            {
                m_PlayerNames[playerModel.Name] = playerModel.Id;
            }
        }

        var json = playerModel.ToJson(m_PlayerJsonSettings);
        await WriteFileAsync(path, json).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- worlds

    public async Task<WorldModel> GetWorldByNameAsync(string name)
    {
        var path = GetWorldPath(name);
        if (path is null)
        {
            return null!;
        }

        var json = await ReadFileAsync(path).ConfigureAwait(false);
        return json is null ? null! : BsonSerializer.Deserialize<WorldModel>(json);
    }

    public async Task<string> InsertWorldAsync(WorldModel worldModel)
    {
        worldModel.Id ??= ObjectId.GenerateNewId().ToString();
        await SaveWorldAsync(worldModel).ConfigureAwait(false);
        return worldModel.Id;
    }

    // Worlds are stored by name, so saving works even if the in-memory world has no Id yet
    public async Task SaveWorldAsync(WorldModel worldModel)
    {
        var path = GetWorldPath(worldModel.Name) ?? throw new ArgumentException("World has no name", nameof(worldModel));
        worldModel.Id ??= ObjectId.GenerateNewId().ToString();

        var json = await Task.Run(() => worldModel.ToJson(m_WorldJsonSettings)).ConfigureAwait(false);
        await WriteFileAsync(path, json).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- helpers

    // ids come from the client (login token), so only accept a real ObjectId (prevents path tricks)
    private string? GetPlayerPath(string? id)
    {
        if (string.IsNullOrEmpty(id) || !ObjectId.TryParse(id, out var objectId))
        {
            return null;
        }

        return Path.Combine(m_PlayersPath, $"{objectId}.json");
    }

    private string? GetWorldPath(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var c in name.ToUpperInvariant())
        {
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(((int)c).ToString("X4")); // chars like [ ] ^ { } are valid in world names
            }
        }

        var fileName = sb.ToString();
        if (m_ReservedFileNames.IsMatch(fileName))
        {
            // CON, NUL, COM1... are reserved on Windows
            fileName = "%" + ((int)fileName[0]).ToString("X4") + fileName.Substring(1);
        }

        return Path.Combine(m_WorldsPath, fileName + ".json");
    }

    private SemaphoreSlim GetFileLock(string path)
    {
        return m_FileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
    }

    private async Task<string?> ReadFileAsync(string path)
    {
        var gate = GetFileLock(path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return await File.ReadAllTextAsync(path, m_Utf8).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    // write to a temp file then swap, so a crash in the middle never leaves a half written save
    private async Task WriteFileAsync(string path, string content)
    {
        var gate = GetFileLock(path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var tempPath = path + ".tmp";
            await File.WriteAllTextAsync(tempPath, content, m_Utf8).ConfigureAwait(false);
            File.Move(tempPath, path, true);
        }
        finally
        {
            gate.Release();
        }
    }
}
