using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Models;
using Microsoft.Data.Sqlite;

namespace DimensionalRadio.Core.Storage;

/// <summary>作品列表要显示的统计，不塞进 Work 里。</summary>
public sealed record WorkSummary(Work Work, int TrackCount, int SceneCount);

/// <summary>
/// 本地曲库：作品、歌曲、场景、它们之间的关系，加上播放历史。
///
/// 一个应用一个库，所有 SQL 都在这个类里，不拆成一堆仓储接口 —— 那些接口除了让人多点几次跳转没别的作用。
/// 连接用完就关，打开时带上外键约束；写入涉及多张表的一律走事务。
/// </summary>
public sealed class LibraryStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;

    public LibraryStore(string? databasePath = null, bool seed = true)
    {
        _databasePath = databasePath ?? AppPaths.DatabasePath;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString();

        CreateSchema();
        MigrateNormalizationKeys();
        if (seed) SeedIfEmpty();
    }

    /// <summary>
    /// 规范化规则升级后，库里的旧键就全废了，必须按新规则重算一遍。
    /// 重算还会把"以前因为繁简/标点不同被存成两首"的歌合并成一首 —— 不合并的话旧行占着唯一键，
    /// 新算出来的键写不进去，匹配永远差一点。
    /// 用 PRAGMA user_version 记版本，跑过就不再跑。
    /// </summary>
    private void MigrateNormalizationKeys()
    {
        using var connection = Open();

        int version;
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "PRAGMA user_version;";
            version = Convert.ToInt32(read.ExecuteScalar());
        }

        if (version >= 3) return;

        using var transaction = connection.BeginTransaction();
        var touched = 0;
        touched += MergeDuplicateTracks();
        touched += RebuildKeys();

        using (var mark = connection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText = "PRAGMA user_version = 3;";
            mark.ExecuteNonQuery();
        }

        transaction.Commit();
        if (touched > 0) RadioLog.Info($"已按当前清洗规则重建匹配键（{touched} 行）");

        void Run(string sql, params (string Name, object Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            command.ExecuteNonQuery();
        }

        int MergeDuplicateTracks()
        {
            var merged = 0;
            var rows = new List<(int Id, string Title, string Artist)>();

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT id, title, artist FROM tracks;";
                using var reader = select.ExecuteReader();
                while (reader.Read()) rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            }

            var groups = rows.GroupBy(row => (
                Title: SongTitleNormalizer.Key(row.Title),
                Artist: SongTitleNormalizer.ArtistKey(row.Artist)));

            foreach (var group in groups)
            {
                var ordered = group.OrderBy(row => row.Id).ToArray();
                if (ordered.Length < 2) continue;

                var keep = ordered[0].Id;
                foreach (var duplicate in ordered.Skip(1))
                {
                    Run("""
                        INSERT OR IGNORE INTO track_work_relations (track_id, work_id, confidence, relation_type, updated_at)
                        SELECT @keep, work_id, confidence, relation_type, updated_at FROM track_work_relations WHERE track_id = @dup;
                        """, ("@keep", keep), ("@dup", duplicate.Id));
                    Run("DELETE FROM track_work_relations WHERE track_id = @dup;", ("@dup", duplicate.Id));

                    Run("""
                        INSERT OR IGNORE INTO track_aliases (track_id, alias, alias_key)
                        SELECT @keep, alias, alias_key FROM track_aliases WHERE track_id = @dup;
                        """, ("@keep", keep), ("@dup", duplicate.Id));
                    Run("DELETE FROM track_aliases WHERE track_id = @dup;", ("@dup", duplicate.Id));

                    Run("""
                        INSERT OR IGNORE INTO scene_track_relations (track_id, scene_id, priority)
                        SELECT @keep, scene_id, priority FROM scene_track_relations WHERE track_id = @dup;
                        """, ("@keep", keep), ("@dup", duplicate.Id));
                    Run("DELETE FROM scene_track_relations WHERE track_id = @dup;", ("@dup", duplicate.Id));

                    Run("DELETE FROM play_history WHERE track_id = @dup;", ("@dup", duplicate.Id));
                    Run("DELETE FROM tracks WHERE id = @dup;", ("@dup", duplicate.Id));
                    merged++;
                }
            }

            return merged;
        }

        int RebuildKeys()
        {
            var rows = 0;

            rows += RebuildTable("SELECT id, name FROM works", "UPDATE works SET name_key = @key WHERE id = @id",
                reader => (reader.GetInt32(0), SongTitleNormalizer.Key(reader.GetString(1)), null));

            rows += RebuildTable("SELECT work_id, alias FROM work_aliases",
                "UPDATE work_aliases SET alias_key = @key WHERE work_id = @id AND alias = @extra",
                reader => (reader.GetInt32(0), SongTitleNormalizer.Key(reader.GetString(1)), reader.GetString(1)));

            rows += RebuildTable("SELECT track_id, alias FROM track_aliases",
                "UPDATE track_aliases SET alias_key = @key WHERE track_id = @id AND alias = @extra",
                reader => (reader.GetInt32(0), SongTitleNormalizer.Key(reader.GetString(1)), reader.GetString(1)));

            rows += RebuildTable("SELECT id, title, artist FROM tracks",
                "UPDATE tracks SET title_key = @key, artist_key = @extra WHERE id = @id",
                reader => (reader.GetInt32(0),
                    SongTitleNormalizer.Key(reader.GetString(1)),
                    SongTitleNormalizer.ArtistKey(reader.GetString(2))));

            return rows;
        }

        int RebuildTable(string selectSql, string updateSql, Func<SqliteDataReader, (int Id, string Key, string? Extra)> map)
        {
            var rows = new List<(int Id, string Key, string? Extra)>();

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = selectSql;
                using var reader = select.ExecuteReader();
                while (reader.Read()) rows.Add(map(reader));
            }

            foreach (var row in rows)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = updateSql;
                update.Parameters.AddWithValue("@key", row.Key);
                update.Parameters.AddWithValue("@id", row.Id);
                if (row.Extra is not null) update.Parameters.AddWithValue("@extra", row.Extra);
                update.ExecuteNonQuery();
            }

            return rows.Count;
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();

        return connection;
    }

    private void CreateSchema()
    {
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS works (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                name          TEXT NOT NULL,
                name_key      TEXT NOT NULL,
                original_name TEXT NOT NULL DEFAULT '',
                created_at    TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS work_aliases (
                work_id   INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
                alias     TEXT NOT NULL,
                alias_key TEXT NOT NULL,
                PRIMARY KEY (work_id, alias_key)
            );

            CREATE TABLE IF NOT EXISTS tracks (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                title       TEXT NOT NULL,
                artist      TEXT NOT NULL,
                album       TEXT NOT NULL DEFAULT '',
                source_name TEXT NOT NULL DEFAULT '',
                title_key   TEXT NOT NULL,
                artist_key  TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                UNIQUE (title_key, artist_key)
            );

            CREATE TABLE IF NOT EXISTS track_aliases (
                track_id  INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
                alias     TEXT NOT NULL,
                alias_key TEXT NOT NULL,
                PRIMARY KEY (track_id, alias_key)
            );

            CREATE TABLE IF NOT EXISTS track_work_relations (
                track_id      INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
                work_id       INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
                confidence    REAL NOT NULL,
                relation_type TEXT NOT NULL,
                updated_at    TEXT NOT NULL,
                PRIMARY KEY (track_id, work_id)
            );

            CREATE TABLE IF NOT EXISTS scenes (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                work_id         INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
                name            TEXT NOT NULL,
                resource_path   TEXT NOT NULL DEFAULT '',
                resource_type   TEXT NOT NULL DEFAULT 'Video',
                is_enabled      INTEGER NOT NULL DEFAULT 1,
                is_default      INTEGER NOT NULL DEFAULT 0,
                target_monitors TEXT
            );

            CREATE TABLE IF NOT EXISTS scene_track_relations (
                track_id INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
                scene_id INTEGER NOT NULL REFERENCES scenes(id) ON DELETE CASCADE,
                priority INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (track_id, scene_id)
            );

            CREATE TABLE IF NOT EXISTS play_history (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                track_id  INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
                work_id   INTEGER,
                scene_id  INTEGER,
                played_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS wallpaper_offsets (
                video_key      TEXT PRIMARY KEY,
                source_id      TEXT NOT NULL DEFAULT '',
                video_path     TEXT NOT NULL DEFAULT '',
                offset_seconds REAL NOT NULL,
                updated_at     TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS resource_usage (
                resource_path TEXT PRIMARY KEY,
                played_at     TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_tracks_title ON tracks(title_key);
            CREATE INDEX IF NOT EXISTS ix_scenes_work ON scenes(work_id);
            CREATE INDEX IF NOT EXISTS ix_history_time ON play_history(played_at DESC);
            CREATE INDEX IF NOT EXISTS ix_work_aliases_work ON work_aliases(work_id);
            CREATE INDEX IF NOT EXISTS ix_relations_work ON track_work_relations(work_id);
            CREATE INDEX IF NOT EXISTS ix_relations_track ON track_work_relations(track_id);
            """;
        command.ExecuteNonQuery();

        // 兼容老版本曲库：安全补列 scenes.target_monitors。
        try
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE scenes ADD COLUMN target_monitors TEXT;";
            alter.ExecuteNonQuery();
        }
        catch
        {
            // 列已存在时忽略。
        }
    }

    // ---------------------------------------------------------------- 壁纸偏差

    public WallpaperOffset? GetWallpaperOffset(string videoKey)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT video_key, source_id, video_path, offset_seconds, updated_at
            FROM wallpaper_offsets WHERE video_key = @key;
            """;
        command.Parameters.AddWithValue("@key", videoKey);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new WallpaperOffset(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetDouble(3),
            DateTimeOffset.Parse(reader.GetString(4)));
    }

    public IReadOnlyList<WallpaperOffset> GetAllWallpaperOffsets()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT video_key, source_id, video_path, offset_seconds, updated_at
            FROM wallpaper_offsets;
            """;

        using var reader = command.ExecuteReader();
        var offsets = new List<WallpaperOffset>();
        while (reader.Read())
        {
            offsets.Add(new WallpaperOffset(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetDouble(3),
                DateTimeOffset.Parse(reader.GetString(4))));
        }

        return offsets;
    }

    public void SaveWallpaperOffset(WallpaperOffset offset)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO wallpaper_offsets (video_key, source_id, video_path, offset_seconds, updated_at)
            VALUES (@key, @source, @path, @offset, @updated)
            ON CONFLICT(video_key) DO UPDATE SET
                source_id      = excluded.source_id,
                video_path     = excluded.video_path,
                offset_seconds = excluded.offset_seconds,
                updated_at     = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("@key", offset.VideoKey);
        command.Parameters.AddWithValue("@source", offset.SourceId);
        command.Parameters.AddWithValue("@path", offset.VideoPath);
        command.Parameters.AddWithValue("@offset", offset.OffsetSeconds);
        command.Parameters.AddWithValue("@updated", offset.UpdatedAt.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void DeleteWallpaperOffset(string videoKey)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM wallpaper_offsets WHERE video_key = @key;";
        command.Parameters.AddWithValue("@key", videoKey);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 视频文件被清掉后，连同它的壁纸偏差记忆和播放时间一起删。
    /// 偏差按键（BV 号或小写路径）匹配，播放时间按完整路径匹配；以后重新下载同一段视频
    /// 不会翻出上一次手动调过的旧偏差。
    /// </summary>
    /// <returns>删掉的记忆条数。</returns>
    public int DeleteVideoMemories(IEnumerable<string> videoPaths)
    {
        var paths = videoPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0) return 0;

        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var removed = 0;

            foreach (var path in paths)
            {
                using (var offset = connection.CreateCommand())
                {
                    offset.Transaction = transaction;
                    offset.CommandText = """
                        DELETE FROM wallpaper_offsets
                        WHERE video_path = @path COLLATE NOCASE
                           OR video_key = @key COLLATE NOCASE;
                        """;
                    offset.Parameters.AddWithValue("@path", path);
                    offset.Parameters.AddWithValue("@key", WallpaperOffsetKeys.For(path));
                    removed += offset.ExecuteNonQuery();
                }

                using (var usage = connection.CreateCommand())
                {
                    usage.Transaction = transaction;
                    usage.CommandText = "DELETE FROM resource_usage WHERE resource_path = @path COLLATE NOCASE;";
                    usage.Parameters.AddWithValue("@path", path);
                    removed += usage.ExecuteNonQuery();
                }
            }

            transaction.Commit();

            if (removed > 0) RadioLog.Info($"已清理 {removed} 条视频壁纸记忆");
            return removed;
        }
        catch (SqliteException exception)
        {
            // 记忆清理失败不该反过来让视频也删不掉，记下来下次再说。
            RadioLog.Warn("清理视频壁纸记忆失败", exception);
            return 0;
        }
    }

    /// <summary>
    /// 以文件系统为准对账壁纸记忆：文件不存在就删掉偏差和播放时间；
    /// 同一段 B 站视频只是换了路径时，把记忆跟到新文件上。
    /// 空 <c>video_path</c> 的轻量包预置记忆是给未来下载准备的，不能因为当前没有文件就删。
    /// </summary>
    /// <param name="videoDirectory">下载目录，参与视频身份扫描。</param>
    /// <param name="extraVideoPaths">下载目录之外还需要认作“在用”的视频，例如默认场景。</param>
    public VideoMemoryReconcileResult ReconcileVideoMemories(
        string? videoDirectory = null,
        IEnumerable<string>? extraVideoPaths = null)
    {
        try
        {
            var offsets = GetAllWallpaperOffsets();
            var usage = ReadResourceUsage();
            var inventory = BuildVideoInventory(videoDirectory, extraVideoPaths);

            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var removedOffsets = 0;
            var removedUsage = 0;
            var relocated = 0;

            foreach (var offset in offsets)
            {
                // 预置记忆没有绑定具体文件，留给以后下载的同 BV 视频用。
                if (string.IsNullOrWhiteSpace(offset.VideoPath)) continue;
                if (File.Exists(offset.VideoPath)) continue;

                var replacement = FindReplacement(offset, inventory);
                if (replacement is null)
                {
                    using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM wallpaper_offsets WHERE video_key = @key;";
                    delete.Parameters.AddWithValue("@key", offset.VideoKey);
                    removedOffsets += delete.ExecuteNonQuery();
                    continue;
                }

                // 播放时间跟着文件走，否则重新绑定同一段视频后会被当成“很久没播”。
                using (var moveUsage = connection.CreateCommand())
                {
                    moveUsage.Transaction = transaction;
                    moveUsage.CommandText = """
                        INSERT INTO resource_usage (resource_path, played_at)
                        SELECT @newPath, played_at FROM resource_usage
                        WHERE resource_path = @oldPath COLLATE NOCASE
                        ON CONFLICT(resource_path) DO UPDATE SET
                            played_at = MAX(resource_usage.played_at, excluded.played_at);
                        DELETE FROM resource_usage WHERE resource_path = @oldPath COLLATE NOCASE;
                        """;
                    moveUsage.Parameters.AddWithValue("@newPath", replacement);
                    moveUsage.Parameters.AddWithValue("@oldPath", offset.VideoPath);
                    moveUsage.ExecuteNonQuery();
                }

                var newKey = WallpaperOffsetKeys.For(replacement);
                var conflict = 0;
                using (var exists = connection.CreateCommand())
                {
                    exists.Transaction = transaction;
                    exists.CommandText = """
                        SELECT COUNT(*) FROM wallpaper_offsets
                        WHERE video_key = @newKey COLLATE NOCASE AND video_key <> @oldKey COLLATE NOCASE;
                        """;
                    exists.Parameters.AddWithValue("@newKey", newKey);
                    exists.Parameters.AddWithValue("@oldKey", offset.VideoKey);
                    conflict = Convert.ToInt32(exists.ExecuteScalar());
                }

                using (var update = connection.CreateCommand())
                {
                    update.Transaction = transaction;
                    update.CommandText = conflict > 0
                        // 新路径已经有一条记忆时保留那一条，旧的这条只负责退场。
                        ? "DELETE FROM wallpaper_offsets WHERE video_key = @oldKey;"
                        : newKey.Equals(offset.VideoKey, StringComparison.OrdinalIgnoreCase)
                            ? "UPDATE wallpaper_offsets SET video_path = @newPath WHERE video_key = @oldKey;"
                            : """
                              UPDATE wallpaper_offsets
                              SET video_key = @newKey, video_path = @newPath
                              WHERE video_key = @oldKey;
                              """;
                    update.Parameters.AddWithValue("@newKey", newKey);
                    update.Parameters.AddWithValue("@newPath", replacement);
                    update.Parameters.AddWithValue("@oldKey", offset.VideoKey);
                    update.ExecuteNonQuery();
                }

                relocated++;
            }

            // 播放时间单独对账：文件已经不在的，留着也只会让清理器误判。
            foreach (var path in usage.Keys)
            {
                if (File.Exists(path)) continue;

                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM resource_usage WHERE resource_path = @path COLLATE NOCASE;";
                delete.Parameters.AddWithValue("@path", path);
                removedUsage += delete.ExecuteNonQuery();
            }

            transaction.Commit();

            var result = new VideoMemoryReconcileResult(removedOffsets, removedUsage, relocated);
            if (result.Total > 0)
                RadioLog.Info($"壁纸记忆对账：移除偏差 {removedOffsets} 条、播放记录 {removedUsage} 条，跟随文件迁移 {relocated} 条");

            return result;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 对账只是清理，失败不能让启动或打开壁纸中心跟着失败。
            RadioLog.Warn("壁纸记忆对账失败", exception);
            return new VideoMemoryReconcileResult(0, 0, 0);
        }
    }

    private Dictionary<string, string> BuildVideoInventory(
        string? videoDirectory,
        IEnumerable<string>? extraVideoPaths)
    {
        var inventory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

            var full = Path.GetFullPath(path);
            var key = WallpaperOffsetKeys.For(full);
            if (key.Length > 0) inventory.TryAdd(key, full);
        }

        if (!string.IsNullOrWhiteSpace(videoDirectory) && Directory.Exists(videoDirectory))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(videoDirectory))
                    Add(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RadioLog.Warn($"扫描下载目录参与壁纸记忆对账失败：{videoDirectory}", exception);
            }
        }

        foreach (var scene in GetScenes())
            Add(scene.ResourcePath);

        if (extraVideoPaths is not null)
            foreach (var path in extraVideoPaths)
                Add(path);

        return inventory;
    }

    private static string? FindReplacement(WallpaperOffset offset, IReadOnlyDictionary<string, string> inventory)
    {
        if (inventory.TryGetValue(offset.VideoKey, out var byKey)) return byKey;
        if (!string.IsNullOrWhiteSpace(offset.SourceId) &&
            inventory.TryGetValue(offset.SourceId, out var bySource)) return bySource;

        return null;
    }

    // ---------------------------------------------------------------- 作品

    public IReadOnlyList<Work> GetWorks()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, original_name FROM works ORDER BY name;";

        var works = new List<Work>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                works.Add(new Work(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), []));
            }
        }

        // 同一个连接上不能一边开着 reader 一边发新命令，别名等读完再补齐。
        return works
            .Select(work => work with { Aliases = ReadAliases(connection, work.Id) })
            .ToArray();
    }

    public IReadOnlyList<WorkSummary> GetWorkSummaries()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.id, w.name, w.original_name,
                   (SELECT COUNT(*) FROM track_work_relations r WHERE r.work_id = w.id),
                   (SELECT COUNT(*) FROM scenes s WHERE s.work_id = w.id)
            FROM works w
            ORDER BY w.name;
            """;

        var summaries = new List<WorkSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var work = new Work(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), []);
            summaries.Add(new WorkSummary(work, reader.GetInt32(3), reader.GetInt32(4)));
        }

        return summaries;
    }

    public Work? GetWork(int workId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, original_name FROM works WHERE id = @id;";
        command.Parameters.AddWithValue("@id", workId);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var name = reader.GetString(1);
        var original = reader.GetString(2);
        reader.Close();

        return new Work(workId, name, original, ReadAliases(connection, workId));
    }

    public int CreateWork(string name, string originalName, IReadOnlyList<string> aliases)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO works (name, name_key, original_name, created_at)
            VALUES (@name, @key, @original, @now);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("@name", name.Trim());
        command.Parameters.AddWithValue("@key", SongTitleNormalizer.Key(name));
        command.Parameters.AddWithValue("@original", originalName?.Trim() ?? string.Empty);
        command.Parameters.AddWithValue("@now", DateTimeOffset.Now.ToString("O"));

        var workId = Convert.ToInt32(command.ExecuteScalar());
        WriteAliases(connection, transaction, workId, aliases);

        transaction.Commit();
        return workId;
    }

    public void UpdateWork(int workId, string name, string originalName, IReadOnlyList<string> aliases)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE works SET name = @name, name_key = @key, original_name = @original WHERE id = @id;
            DELETE FROM work_aliases WHERE work_id = @id;
            """;
        command.Parameters.AddWithValue("@name", name.Trim());
        command.Parameters.AddWithValue("@key", SongTitleNormalizer.Key(name));
        command.Parameters.AddWithValue("@original", originalName?.Trim() ?? string.Empty);
        command.Parameters.AddWithValue("@id", workId);
        command.ExecuteNonQuery();

        WriteAliases(connection, transaction, workId, aliases);
        transaction.Commit();
    }

    /// <summary>删作品会连带删掉它的场景和歌曲关系，歌本身还留在库里。</summary>
    public void DeleteWork(int workId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM works WHERE id = @id;";
        command.Parameters.AddWithValue("@id", workId);
        command.ExecuteNonQuery();
    }

    private static IReadOnlyList<string> ReadAliases(SqliteConnection connection, int workId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT alias FROM work_aliases WHERE work_id = @id ORDER BY alias;";
        command.Parameters.AddWithValue("@id", workId);

        var aliases = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) aliases.Add(reader.GetString(0));
        return aliases;
    }

    private static void WriteAliases(SqliteConnection connection, SqliteTransaction transaction, int workId, IReadOnlyList<string> aliases)
    {
        foreach (var alias in aliases.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct())
        {
            var key = SongTitleNormalizer.Key(alias);
            if (key.Length == 0) continue;

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO work_aliases (work_id, alias, alias_key) VALUES (@id, @alias, @key);
                """;
            command.Parameters.AddWithValue("@id", workId);
            command.Parameters.AddWithValue("@alias", alias.Trim());
            command.Parameters.AddWithValue("@key", key);
            command.ExecuteNonQuery();
        }
    }

    // ---------------------------------------------------------------- 歌曲

    /// <summary>
    /// 播放器送来的歌记进库里；同一首歌（标题键 + 主歌手键）只存一条，专辑和来源按最新一次更新。
    /// </summary>
    public LibraryTrack EnsureTrack(TrackIdentity track)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO tracks (title, artist, album, source_name, title_key, artist_key, created_at)
            VALUES (@title, @artist, @album, @source, @titleKey, @artistKey, @now)
            ON CONFLICT(title_key, artist_key) DO UPDATE SET
                title = excluded.title,
                album = excluded.album,
                source_name = excluded.source_name
            RETURNING id, title, artist, album, source_name;
            """;
        command.Parameters.AddWithValue("@title", track.Title);
        command.Parameters.AddWithValue("@artist", track.Artist);
        command.Parameters.AddWithValue("@album", track.Album);
        command.Parameters.AddWithValue("@source", track.SourceName);
        command.Parameters.AddWithValue("@titleKey", track.NormalizedTitle);
        command.Parameters.AddWithValue("@artistKey", track.NormalizedArtist);
        command.Parameters.AddWithValue("@now", DateTimeOffset.Now.ToString("O"));

        using var reader = command.ExecuteReader();
        reader.Read();
        return new LibraryTrack(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
    }

    /// <summary>手动建一首歌（播放器报不出正确元数据时用）。</summary>
    public LibraryTrack AddTrack(string title, string artist, string album)
    {
        var identity = new TrackIdentity(
            title.Trim(),
            artist.Trim(),
            album.Trim(),
            string.Empty,
            "手动添加",
            SongTitleNormalizer.Key(title),
            SongTitleNormalizer.ArtistKey(artist));

        return EnsureTrack(identity);
    }

    public IReadOnlyList<LibraryTrack> GetTracksOfWork(int workId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.id, t.title, t.artist, t.album, t.source_name
            FROM tracks t
            JOIN track_work_relations r ON r.track_id = t.id
            WHERE r.work_id = @id
            ORDER BY t.title;
            """;
        command.Parameters.AddWithValue("@id", workId);

        var tracks = new List<LibraryTrack>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            tracks.Add(new LibraryTrack(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return tracks;
    }

    public IReadOnlyList<string> GetTrackAliases(int trackId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT alias FROM track_aliases WHERE track_id = @id ORDER BY alias;";
        command.Parameters.AddWithValue("@id", trackId);

        var aliases = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) aliases.Add(reader.GetString(0));
        return aliases;
    }

    public void SetTrackAliases(int trackId, IReadOnlyList<string> aliases)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM track_aliases WHERE track_id = @id;";
            delete.Parameters.AddWithValue("@id", trackId);
            delete.ExecuteNonQuery();
        }

        foreach (var alias in aliases.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct())
        {
            var key = SongTitleNormalizer.Key(alias);
            if (key.Length == 0) continue;

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO track_aliases (track_id, alias, alias_key) VALUES (@id, @alias, @key);";
            insert.Parameters.AddWithValue("@id", trackId);
            insert.Parameters.AddWithValue("@alias", alias.Trim());
            insert.Parameters.AddWithValue("@key", key);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>把歌挂到作品上。一首歌只归属一个作品，先清掉旧关系再写。</summary>
    public void LinkTrackToWork(int trackId, int workId, double confidence, bool manual)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM track_work_relations WHERE track_id = @track;";
            delete.Parameters.AddWithValue("@track", trackId);
            delete.ExecuteNonQuery();
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO track_work_relations (track_id, work_id, confidence, relation_type, updated_at)
            VALUES (@track, @work, @confidence, @type, @now);
            """;
        insert.Parameters.AddWithValue("@track", trackId);
        insert.Parameters.AddWithValue("@work", workId);
        insert.Parameters.AddWithValue("@confidence", confidence);
        insert.Parameters.AddWithValue("@type", manual ? "manual" : "auto");
        insert.Parameters.AddWithValue("@now", DateTimeOffset.Now.ToString("O"));
        insert.ExecuteNonQuery();

        transaction.Commit();
    }

    public void UnlinkTrack(int trackId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var delWork = connection.CreateCommand())
        {
            delWork.Transaction = transaction;
            delWork.CommandText = "DELETE FROM track_work_relations WHERE track_id = @id;";
            delWork.Parameters.AddWithValue("@id", trackId);
            delWork.ExecuteNonQuery();
        }

        using (var delScene = connection.CreateCommand())
        {
            delScene.Transaction = transaction;
            delScene.CommandText = "DELETE FROM scene_track_relations WHERE track_id = @id;";
            delScene.Parameters.AddWithValue("@id", trackId);
            delScene.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    // ---------------------------------------------------------------- 场景

    /// <summary>
    /// 所有场景绑定的壁纸文件路径。清理下载目录时拿它当白名单，
    /// 目录里有、名单里没有的才是没人用的。
    /// </summary>
    public IReadOnlyList<string> BoundResourcePaths()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT resource_path FROM scenes WHERE resource_path <> ''";

        using var reader = command.ExecuteReader();
        var paths = new List<string>();

        while (reader.Read()) paths.Add(reader.GetString(0));

        return paths;
    }

    // ---------------------------------------------------------------- 资源使用时间

    /// <summary>
    /// 记一次资源被真正摆上桌面的时刻。壁纸切换的统一入口调它，
    /// 下载目录清理靠这份时间判"三天没播放"。
    /// </summary>
    public void TouchResourcePlayed(string resourcePath)
    {
        if (string.IsNullOrWhiteSpace(resourcePath)) return;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO resource_usage (resource_path, played_at) VALUES (@path, @now)
            ON CONFLICT(resource_path) DO UPDATE SET played_at = @now;
            """;
        command.Parameters.AddWithValue("@path", resourcePath);
        command.Parameters.AddWithValue("@now", DateTimeOffset.Now.ToString("O"));
        command.ExecuteNonQuery();
    }

    /// <summary>每个资源最后一次摆上桌面的时刻（本地时间）。没记录过的不在字典里。</summary>
    public IReadOnlyDictionary<string, DateTime> ReadResourceUsage()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT resource_path, played_at FROM resource_usage";

        var usage = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (DateTimeOffset.TryParse(reader.GetString(1), out var played))
                usage[reader.GetString(0)] = played.LocalDateTime;
        }

        return usage;
    }

    public IReadOnlyList<Scene> GetScenes(int? workId = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.work_id, w.name, s.name, s.resource_path, s.resource_type, s.is_enabled, s.is_default, s.target_monitors
            FROM scenes s
            JOIN works w ON w.id = s.work_id
            WHERE (@work IS NULL OR s.work_id = @work)
            ORDER BY w.name, s.is_default DESC, s.name;
            """;
        command.Parameters.AddWithValue("@work", workId is null ? DBNull.Value : workId);

        var scenes = new List<Scene>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            scenes.Add(new Scene(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                Enum.TryParse<SceneResourceType>(reader.GetString(5), out var type) ? type : SceneResourceType.Video,
                reader.GetInt64(6) != 0,
                reader.GetInt64(7) != 0,
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return scenes;
    }

    public Scene? GetScene(int sceneId) => GetScenes().FirstOrDefault(scene => scene.Id == sceneId);

    public Scene? GetDefaultScene(int workId) =>
        GetScenes(workId).FirstOrDefault(scene => scene.IsDefault && scene.IsEnabled);

    public Scene? GetSceneForTrack(int trackId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.work_id, w.name, s.name, s.resource_path, s.resource_type, s.is_enabled, s.is_default, s.target_monitors
            FROM scene_track_relations r
            JOIN scenes s ON s.id = r.scene_id
            JOIN works w ON w.id = s.work_id
            WHERE r.track_id = @track AND s.is_enabled = 1
            ORDER BY r.priority, s.id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@track", trackId);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new Scene(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            Enum.TryParse<SceneResourceType>(reader.GetString(5), out var type) ? type : SceneResourceType.Video,
            reader.GetInt64(6) != 0,
            reader.GetInt64(7) != 0,
            reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    public int CreateScene(int workId, string name, string resourcePath, SceneResourceType type, bool isDefault)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        if (isDefault) ClearDefaultScene(connection, transaction, workId);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO scenes (work_id, name, resource_path, resource_type, is_enabled, is_default)
            VALUES (@work, @name, @path, @type, 1, @default);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("@work", workId);
        command.Parameters.AddWithValue("@name", name.Trim());
        command.Parameters.AddWithValue("@path", resourcePath);
        command.Parameters.AddWithValue("@type", type.ToString());
        command.Parameters.AddWithValue("@default", isDefault ? 1 : 0);

        var sceneId = Convert.ToInt32(command.ExecuteScalar());
        transaction.Commit();
        return sceneId;
    }

    public void UpdateScene(Scene scene)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        if (scene.IsDefault) ClearDefaultScene(connection, transaction, scene.WorkId);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE scenes
            SET name = @name, resource_path = @path, resource_type = @type, is_enabled = @enabled, is_default = @default, target_monitors = @monitors
            WHERE id = @id;
            """;
        command.Parameters.AddWithValue("@name", scene.Name.Trim());
        command.Parameters.AddWithValue("@path", scene.ResourcePath);
        command.Parameters.AddWithValue("@type", scene.ResourceType.ToString());
        command.Parameters.AddWithValue("@enabled", scene.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("@default", scene.IsDefault ? 1 : 0);
        command.Parameters.AddWithValue("@monitors", string.IsNullOrWhiteSpace(scene.TargetMonitors) ? DBNull.Value : scene.TargetMonitors);
        command.Parameters.AddWithValue("@id", scene.Id);
        command.ExecuteNonQuery();

        transaction.Commit();
    }

    public void DeleteScene(int sceneId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM scenes WHERE id = @id;";
        command.Parameters.AddWithValue("@id", sceneId);
        command.ExecuteNonQuery();
    }

    /// <summary>场景的歌曲关联：哪些歌进这个场景。</summary>
    public IReadOnlyList<LibraryTrack> GetSceneTracks(int sceneId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.id, t.title, t.artist, t.album, t.source_name
            FROM tracks t
            JOIN scene_track_relations r ON r.track_id = t.id
            WHERE r.scene_id = @id
            ORDER BY t.title;
            """;
        command.Parameters.AddWithValue("@id", sceneId);

        var tracks = new List<LibraryTrack>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            tracks.Add(new LibraryTrack(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return tracks;
    }

    public void SetSceneTracks(int sceneId, IReadOnlyList<int> trackIds)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM scene_track_relations WHERE scene_id = @id;";
            delete.Parameters.AddWithValue("@id", sceneId);
            delete.ExecuteNonQuery();
        }

        foreach (var trackId in trackIds.Distinct())
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO scene_track_relations (track_id, scene_id, priority) VALUES (@track, @scene, 0);";
            insert.Parameters.AddWithValue("@track", trackId);
            insert.Parameters.AddWithValue("@scene", sceneId);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// 把单首歌曲绑定到指定场景：先清掉这首歌原有场景绑定（避免旧场景因 ID 更小抢占），
    /// 再写入新绑定；不影响目标场景上已经绑定的其他歌曲。
    /// </summary>
    public void BindTrackToScene(int trackId, int sceneId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM scene_track_relations WHERE track_id = @track;";
            delete.Parameters.AddWithValue("@track", trackId);
            delete.ExecuteNonQuery();
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO scene_track_relations (track_id, scene_id, priority) VALUES (@track, @scene, 0);";
            insert.Parameters.AddWithValue("@track", trackId);
            insert.Parameters.AddWithValue("@scene", sceneId);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// 添加歌曲到作品后，尝试按清晰规则自动关联同作品下的同名场景：
    /// 1. 仅限同一作品内，且该歌曲尚未在该作品下绑定专属场景；
    /// 2. 优先精确同名（忽略首尾空白与大小写），唯一命中即关联；
    /// 3. 其次走 <see cref="SongTitleNormalizer.Key"/> 规范化比对（去全角/标点空格/繁简/非版本译名括号，保留 Live、Remix 等版本词），
    ///    要求规范化键长度 &gt;= 2 且唯一命中；
    /// 4. 采用追加写入（不覆盖该场景原有绑定的其他歌曲）。
    /// </summary>
    public Scene? TryAutoBindTrackToMatchingScene(int workId, LibraryTrack track)
    {
        var trimmedTitle = track.Title.Trim();
        if (trimmedTitle.Length == 0) return null;

        using var connection = Open();
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = """
                SELECT 1
                FROM scene_track_relations r
                JOIN scenes s ON s.id = r.scene_id
                WHERE r.track_id = @track AND s.work_id = @work
                LIMIT 1;
                """;
            exists.Parameters.AddWithValue("@track", track.Id);
            exists.Parameters.AddWithValue("@work", workId);
            if (exists.ExecuteScalar() is not null) return null;
        }

        var scenes = GetScenes(workId);
        if (scenes.Count == 0) return null;

        Scene? matched = null;

        var exact = scenes
            .Where(s => string.Equals(s.Name.Trim(), trimmedTitle, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1)
        {
            matched = exact[0];
        }
        else if (exact.Count == 0)
        {
            var titleKey = SongTitleNormalizer.Key(trimmedTitle);
            if (titleKey.Length >= 2)
            {
                var normalized = scenes
                    .Where(s =>
                    {
                        var sceneKey = SongTitleNormalizer.Key(s.Name);
                        return sceneKey.Length >= 2 && string.Equals(sceneKey, titleKey, StringComparison.Ordinal);
                    })
                    .ToList();
                if (normalized.Count == 1) matched = normalized[0];
            }
        }

        if (matched is null) return null;

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO scene_track_relations (track_id, scene_id, priority) VALUES (@track, @scene, 0);";
        insert.Parameters.AddWithValue("@track", track.Id);
        insert.Parameters.AddWithValue("@scene", matched.Id);
        insert.ExecuteNonQuery();

        return matched;
    }

    private static void ClearDefaultScene(SqliteConnection connection, SqliteTransaction transaction, int workId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE scenes SET is_default = 0 WHERE work_id = @work;";
        command.Parameters.AddWithValue("@work", workId);
        command.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- 匹配原语

    /// <summary>
    /// 查这首歌以前是不是已经认过。手动关联优先，其次自动匹配。
    /// 返回的置信度是当初记下的分数，不是现在算的。
    /// </summary>
    public (Work Work, double Confidence, MatchKind Kind)? FindKnownRelation(string titleKey, string artistKey)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.id, w.name, w.original_name, r.confidence, r.relation_type
            FROM tracks t
            JOIN track_work_relations r ON r.track_id = t.id
            JOIN works w ON w.id = r.work_id
            WHERE t.title_key = @title AND t.artist_key = @artist
            ORDER BY CASE r.relation_type WHEN 'manual' THEN 0 ELSE 1 END
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@title", titleKey);
        command.Parameters.AddWithValue("@artist", artistKey);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var kind = reader.GetString(4) == "manual" ? MatchKind.Manual : MatchKind.Exact;
        return (new Work(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), []), reader.GetDouble(3), kind);
    }

    /// <summary>标题对上了但歌手不一样：多半是同名不同曲，分数故意压低，默认阈值下不会自动切。</summary>
    public (Work Work, double Confidence, MatchKind Kind)? FindSameTitleOtherArtist(string titleKey)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.id, w.name, w.original_name
            FROM tracks t
            JOIN track_work_relations r ON r.track_id = t.id
            JOIN works w ON w.id = r.work_id
            WHERE t.title_key = @title
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@title", titleKey);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return (new Work(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), []), 0.55, MatchKind.Exact);
    }

    /// <summary>按歌曲别名查。别名表里存的是用户认可过的写法。</summary>
    public (Work Work, double Confidence, MatchKind Kind)? FindByTrackAlias(string titleKey)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.id, w.name, w.original_name, r.relation_type
            FROM track_aliases a
            JOIN track_work_relations r ON r.track_id = a.track_id
            JOIN works w ON w.id = r.work_id
            WHERE a.alias_key = @key
            ORDER BY CASE r.relation_type WHEN 'manual' THEN 0 ELSE 1 END
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@key", titleKey);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var kind = reader.GetString(3) == "manual" ? MatchKind.Manual : MatchKind.Alias;
        return (new Work(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), []), 0.9, kind);
    }

    // ---------------------------------------------------------------- 播放历史

    /// <summary>记一条播放历史。同一首歌只留最新一次，列表里不刷屏。</summary>
    public void RecordPlay(int trackId, int? workId, int? sceneId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM play_history WHERE track_id = @track;";
            delete.Parameters.AddWithValue("@track", trackId);
            delete.ExecuteNonQuery();
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO play_history (track_id, work_id, scene_id, played_at) VALUES (@track, @work, @scene, @now);

            DELETE FROM play_history WHERE id NOT IN (
                SELECT id FROM play_history ORDER BY played_at DESC LIMIT 5000
            );
            """;
        insert.Parameters.AddWithValue("@track", trackId);
        insert.Parameters.AddWithValue("@work", workId ?? (object)DBNull.Value);
        insert.Parameters.AddWithValue("@scene", sceneId ?? (object)DBNull.Value);
        insert.Parameters.AddWithValue("@now", DateTimeOffset.Now.ToString("O"));
        insert.ExecuteNonQuery();

        transaction.Commit();
    }

    public IReadOnlyList<PlayHistoryEntry> GetRecentPlays(int count = 8)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.track_id, t.title, t.artist, COALESCE(w.name, ''), COALESCE(s.name, ''), p.played_at
            FROM play_history p
            JOIN tracks t ON t.id = p.track_id
            LEFT JOIN works w ON w.id = p.work_id
            LEFT JOIN scenes s ON s.id = p.scene_id
            ORDER BY p.played_at DESC
            LIMIT @count;
            """;
        command.Parameters.AddWithValue("@count", count);

        var entries = new List<PlayHistoryEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new PlayHistoryEntry(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                DateTimeOffset.TryParse(reader.GetString(5), out var playedAt) ? playedAt : DateTimeOffset.MinValue));
        }

        return entries;
    }

    public sealed record ListeningTrackRank(string Title, string Artist, string WorkName, int PlayCount);
    public sealed record ListeningNameRank(string Name, int PlayCount);

    public sealed record FavoriteWorkSpotlight(
        int WorkId,
        string Name,
        string OriginalName,
        int PlayCount,
        int UniqueTrackCount,
        string TopTrackTitle,
        string? SceneResourcePath,
        SceneResourceType SceneResourceType);

    public sealed record ListeningStatsReport(
        int TotalPlays,
        int UniqueTracks,
        int UniqueArtists,
        int UniqueWorks,
        int ActiveDays,
        int PeakHour,
        DateTimeOffset? FirstPlayAt,
        IReadOnlyList<ListeningTrackRank> TopTracks,
        IReadOnlyList<ListeningNameRank> TopArtists,
        IReadOnlyList<ListeningNameRank> TopWorks,
        FavoriteWorkSpotlight? FavoriteWork = null);

    /// <summary>清空本机听歌历史记录，不影响曲库、作品与场景。</summary>
    public int ClearPlayHistory()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM play_history;";
        return command.ExecuteNonQuery();
    }

    /// <summary>纯本地统计听歌足迹；recentDays 为 null 时统计全部记录。</summary>
    public ListeningStatsReport GetListeningStats(int? recentDays = null)
    {
        var cutoff = recentDays is > 0 ? DateTimeOffset.Now.AddDays(-recentDays.Value) : (DateTimeOffset?)null;

        var totalPlays = 0;
        var trackCounts = new Dictionary<int, (string Title, string Artist, string WorkName, int Count)>();
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var workCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var workDetails = new Dictionary<int, (string Name, string OriginalName, int Count, HashSet<int> TrackIds, Dictionary<string, int> TrackPlays)>();
        var activeDays = new HashSet<DateOnly>();
        var hourBuckets = new int[24];
        DateTimeOffset? firstPlayAt = null;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.track_id, t.title, t.artist, COALESCE(w.name, ''), p.played_at,
                   COALESCE(p.work_id, 0), COALESCE(w.original_name, '')
            FROM play_history p
            JOIN tracks t ON t.id = p.track_id
            LEFT JOIN works w ON w.id = p.work_id
            ORDER BY p.played_at DESC;
            """;

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!DateTimeOffset.TryParse(reader.GetString(4), out var playedAt))
                    continue;
                if (cutoff is { } minTime && playedAt < minTime)
                    continue;

                var local = playedAt.ToLocalTime();
                totalPlays++;
                activeDays.Add(DateOnly.FromDateTime(local.DateTime));
                hourBuckets[local.Hour]++;
                if (firstPlayAt is null || playedAt < firstPlayAt)
                    firstPlayAt = playedAt;

                var trackId = reader.GetInt32(0);
                var title = reader.GetString(1);
                var artist = reader.GetString(2);
                var workName = reader.GetString(3);
                var workId = reader.GetInt32(5);
                var originalName = reader.GetString(6);

                if (trackCounts.TryGetValue(trackId, out var existing))
                    trackCounts[trackId] = (existing.Title, existing.Artist, string.IsNullOrEmpty(existing.WorkName) ? workName : existing.WorkName, existing.Count + 1);
                else
                    trackCounts[trackId] = (title, artist, workName, 1);

                if (!string.IsNullOrWhiteSpace(artist))
                {
                    var trimmedArtist = artist.Trim();
                    artistCounts[trimmedArtist] = artistCounts.GetValueOrDefault(trimmedArtist) + 1;
                }

                if (!string.IsNullOrWhiteSpace(workName))
                {
                    var trimmedWork = workName.Trim();
                    workCounts[trimmedWork] = workCounts.GetValueOrDefault(trimmedWork) + 1;

                    if (workId > 0)
                    {
                        if (!workDetails.TryGetValue(workId, out var detail))
                        {
                            detail = (trimmedWork, originalName.Trim(), 0, [], new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
                        }
                        detail.Count++;
                        detail.TrackIds.Add(trackId);
                        detail.TrackPlays[title] = detail.TrackPlays.GetValueOrDefault(title) + 1;
                        workDetails[workId] = detail;
                    }
                }
            }
        }

        var peakHour = -1;
        var peakCount = 0;
        for (var h = 0; h < 24; h++)
        {
            if (hourBuckets[h] > peakCount)
            {
                peakCount = hourBuckets[h];
                peakHour = h;
            }
        }

        var topTracks = trackCounts.Values
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Title, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .Select(x => new ListeningTrackRank(x.Title, x.Artist, x.WorkName, x.Count))
            .ToList();

        var topArtists = artistCounts
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(x => new ListeningNameRank(x.Key, x.Value))
            .ToList();

        var topWorks = workCounts
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(x => new ListeningNameRank(x.Key, x.Value))
            .ToList();

        FavoriteWorkSpotlight? favoriteWork = null;
        if (workDetails.Count > 0)
        {
            var top = workDetails
                .OrderByDescending(kv => kv.Value.Count)
                .ThenBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase)
                .First();
            var topTrackTitle = top.Value.TrackPlays
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Key)
                .FirstOrDefault() ?? string.Empty;

            string? scenePath = null;
            var sceneType = SceneResourceType.Video;
            using (var sceneCmd = connection.CreateCommand())
            {
                sceneCmd.CommandText = """
                    SELECT resource_path, resource_type
                    FROM scenes
                    WHERE work_id = @workId AND resource_path != ''
                    ORDER BY is_default DESC, id ASC
                    LIMIT 1;
                    """;
                sceneCmd.Parameters.AddWithValue("@workId", top.Key);
                using var sceneReader = sceneCmd.ExecuteReader();
                if (sceneReader.Read())
                {
                    scenePath = sceneReader.GetString(0);
                    Enum.TryParse(sceneReader.GetString(1), ignoreCase: true, out sceneType);
                }
            }

            favoriteWork = new FavoriteWorkSpotlight(
                top.Key,
                top.Value.Name,
                top.Value.OriginalName,
                top.Value.Count,
                top.Value.TrackIds.Count,
                topTrackTitle,
                scenePath,
                sceneType);
        }

        return new ListeningStatsReport(
            totalPlays,
            trackCounts.Count,
            artistCounts.Count,
            workCounts.Count,
            activeDays.Count,
            peakHour,
            firstPlayAt,
            topTracks,
            topArtists,
            topWorks,
            favoriteWork);
    }

    // ---------------------------------------------------------------- 演示数据

    /// <summary>
    /// 空库时塞两条演示数据：一个作品带默认场景和专属场景，方便第一次启动就看到完整链路。
    /// 场景资源留空，等用户自己指到本地文件；不塞假路径，免得切壁纸时莫名报错。
    /// </summary>
    private void SeedIfEmpty()
    {
        using var connection = Open();
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM works;";
        if (Convert.ToInt32(check.ExecuteScalar()) > 0) return;

        var haruhi = CreateWork("凉宫春日的忧郁", "涼宮ハルヒの憂鬱", ["凉宫春日的忧郁", "涼宮ハルヒの憂鬱", "The Melancholy of Haruhi Suzumiya"]);
        CreateScene(haruhi, "校园日常", string.Empty, SceneResourceType.Video, isDefault: true);
        var festival = CreateScene(haruhi, "学园祭 Live", string.Empty, SceneResourceType.Video, isDefault: false);
        var concert = CreateScene(haruhi, "夜间演出", string.Empty, SceneResourceType.Video, isDefault: false);

        var godKnows = AddTrack("God knows...", "平野綾", "涼宮ハルヒの憂鬱 キャラクターソング");
        var lostMusic = AddTrack("Lost my music", "平野綾", "涼宮ハルヒの憂鬱 キャラクターソング");
        var hareHare = AddTrack("ハレ晴レユカイ", "平野綾", "ハレ晴レユカイ");

        LinkTrackToWork(godKnows.Id, haruhi, 1.0, manual: true);
        LinkTrackToWork(lostMusic.Id, haruhi, 1.0, manual: true);
        LinkTrackToWork(hareHare.Id, haruhi, 1.0, manual: true);

        SetSceneTracks(festival, [godKnows.Id]);
        SetSceneTracks(concert, [lostMusic.Id]);

        var clannad = CreateWork("CLANNAD", "CLANNAD", ["CLANNAD", "团子大家族"]);
        CreateScene(clannad, "樱花坡道", string.Empty, SceneResourceType.Video, isDefault: true);
        var dango = AddTrack("だんご大家族", "茶太", "CLANNAD Original Soundtrack");
        LinkTrackToWork(dango.Id, clannad, 1.0, manual: true);

        RadioLog.Info("曲库为空，已写入演示数据");
    }
}
