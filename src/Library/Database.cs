//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using Microsoft.Data.Sqlite;
using RemoteGameHub.App;

namespace RemoteGameHub.Library;

// The one file this server keeps between runs beside the configuration and the log: the clients
// that have paired and the games found. The schema is migrated here, in order, by version number.
internal sealed class Database : IDisposable
{
    private readonly SqliteConnection _connection;

    internal string Path { get; }

    private Database(SqliteConnection connection, string path)
    {
        _connection = connection;
        Path = path;
    }

    internal static Database Open(string directory)
    {
        var path = System.IO.Path.Combine(directory, AppParameters.Identity.Name + ".db");

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // One process, several threads: the connection is shared and every statement runs under
            // the lock below, so pooling would only hide which thread holds what.
            Pooling = false,
        }.ToString());

        connection.Open();

        // Write-ahead logging, so that a reader is never blocked by the write that is happening at
        // the same moment. A pairing exchange and the startup cleanup can genuinely overlap.
        Execute(connection, "PRAGMA journal_mode = WAL;");
        Execute(connection, "PRAGMA synchronous = NORMAL;");
        Execute(connection, "PRAGMA foreign_keys = ON;");

        var database = new Database(connection, path);
        database.Migrate();

        return database;
    }

    private void Migrate()
    {
        var version = ScalarInt("PRAGMA user_version;");
        var from = version;

        if (version < 1)
        {
            Execute(_connection,
                """
                CREATE TABLE clients (
                    id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    unique_id     TEXT    NOT NULL,
                    name          TEXT    NOT NULL,
                    certificate   TEXT    NOT NULL,
                    fingerprint   TEXT    NOT NULL UNIQUE,
                    paired_at     TEXT    NOT NULL,
                    last_seen_at  TEXT    NOT NULL
                );
                """);

            // Looked up by fingerprint on every request that arrives over TLS, which is all of
            // them once a client is paired.
            Execute(_connection, "CREATE INDEX clients_fingerprint ON clients (fingerprint);");
            Execute(_connection, "PRAGMA user_version = 1;");
            version = 1;
        }

        if (version < 2)
        {
            // The games the scanners found. Rewritten whole on every start rather than maintained
            // incrementally; first_seen_at survives a rescan, everything else the scan overwrites.
            Execute(_connection,
                """
                CREATE TABLE games (
                    id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    source         TEXT    NOT NULL,   -- 'steam' | 'xbox' | 'folder'
                    external_id    TEXT,               -- steam app id, package family name, or NULL
                    title          TEXT    NOT NULL,
                    launch_command TEXT    NOT NULL,   -- what Start-Process is given
                    install_path   TEXT,
                    box_art_path   TEXT,               -- a local file, or NULL
                    first_seen_at  TEXT    NOT NULL,
                    last_seen_at   TEXT    NOT NULL,
                    UNIQUE (source, launch_command)
                );
                """);

            Execute(_connection, "PRAGMA user_version = 2;");
            version = 2;
        }

        if (version < 3)
        {
            // When the online lookup for this game's cover art last ran. No art and no stamp means
            // never looked up; a stamp and no art means nothing was found, and is not asked again.
            Execute(_connection, "ALTER TABLE games ADD COLUMN art_checked_at TEXT;");

            Execute(_connection, "PRAGMA user_version = 3;");
            version = 3;
        }

        if (version < 4)
        {
            // Set on a game a person added or edited on the page: never overwritten by a scanner
            // and never removed for being absent from a scan. A scanner finding it gives way.
            Execute(_connection, "ALTER TABLE games ADD COLUMN manual INTEGER NOT NULL DEFAULT 0;");

            Execute(_connection, "PRAGMA user_version = 4;");
            version = 4;
        }

        if (version < 5)
        {
            // When the game stopped being installed, or was removed from the page. Hidden rather
            // than deleted, so a game that comes back finds its corrected title and chosen cover.
            Execute(_connection, "ALTER TABLE games ADD COLUMN removed_at TEXT;");

            Execute(_connection, "PRAGMA user_version = 5;");
            version = 5;
        }

        if (version < 6)
        {
            // Set when the cover came from the page rather than the background search. Kept apart
            // from "manual" above: a corrected picture does not mean the title is wrong as well.
            Execute(_connection, "ALTER TABLE games ADD COLUMN art_manual INTEGER NOT NULL DEFAULT 0;");

            Execute(_connection, "PRAGMA user_version = 6;");
            version = 6;
        }

        if (version < 7)
        {
            // Whether this server draws the pointer into this game's picture. Off by default:
            // most games draw their own, and two pointers a step apart is worse than none.
            Execute(_connection, "ALTER TABLE games ADD COLUMN pointer INTEGER NOT NULL DEFAULT 0;");

            Execute(_connection, "PRAGMA user_version = 7;");
            version = 7;
        }

        if (version < 8)
        {
            // How much work the encoder puts into this game, as StreamQuality counts it. Two is
            // High, which every game starts at: a quiet one can afford more, a fast one less.
            Execute(_connection, "ALTER TABLE games ADD COLUMN quality INTEGER NOT NULL DEFAULT 2;");

            Execute(_connection, "PRAGMA user_version = 8;");
            version = 8;
        }

        if (version < 9)
        {
            // The starting card for this game, now as SplashMode's number: 1, the default and the
            // old "on", is Auto; 0 is Never; 2 is Always.
            Execute(_connection, "ALTER TABLE games ADD COLUMN starting_card INTEGER NOT NULL DEFAULT 1;");

            Execute(_connection, "PRAGMA user_version = 9;");
            version = 9;
        }

        if (version < 10)
        {
            // Refused addresses, one row each, so a restart does not wipe a run of failures.
            // Deleted when the address is let in again or has been quiet long enough.
            Execute(_connection,
                """
                CREATE TABLE blocks (
                    address       TEXT    PRIMARY KEY,  -- as the guard folds it, one spelling only
                    attempts      INTEGER NOT NULL,     -- failed attempts while this row has lived
                    blocks        INTEGER NOT NULL,     -- refusals in a row; each lengthens the next
                    last_failure  TEXT    NOT NULL,
                    blocked_until TEXT    NOT NULL
                );
                """);

            Execute(_connection, "PRAGMA user_version = 10;");
            version = 10;
        }

        if (version < 11)
        {
            // The desktop scale a stream replaced, per screen. Windows keeps a scale across a
            // restart, so a row still here at a start is a scale to put back (see ScaleStore).
            Execute(_connection,
                """
                CREATE TABLE display_scales (
                    device  TEXT    PRIMARY KEY,  -- \\.\DISPLAYn
                    percent INTEGER NOT NULL      -- the scale to go back to
                );
                """);

            Execute(_connection, "PRAGMA user_version = 11;");
            version = 11;
        }

        if (version < 12)
        {
            // The folder a game starts in when its store names one apart from the install folder
            // (GOG's DOSBox games start in DOSBOX). Null means the install folder.
            Execute(_connection, "ALTER TABLE games ADD COLUMN working_dir TEXT;");

            Execute(_connection, "PRAGMA user_version = 12;");
            version = 12;
        }

        if (version < 13)
        {
            // Battle.net starts a game only by its product code, case and all ("launch S2"); no file
            // of its own maps the install uid to it, so the list lives here, open to additions.
            Execute(_connection,
                """
                CREATE TABLE battlenet_codes (
                    uid  TEXT PRIMARY KEY COLLATE NOCASE,  -- install uid, without a language suffix
                    code TEXT NOT NULL                     -- what --exec="launch" is given
                );

                INSERT INTO battlenet_codes (uid, code) VALUES
                    ('s1', 'S1'), ('s2', 'S2'), ('w3', 'W3'), ('w1r', 'W1R'), ('w2r', 'W2R'),
                    ('wow', 'WoW'), ('wow_classic', 'WoWC'), ('diablo3', 'D3'), ('osi', 'OSI'),
                    ('fenris', 'Fen'), ('anbs', 'ANBS'), ('hs_beta', 'WTCG'), ('heroes', 'Hero'),
                    ('prometheus', 'Pro'), ('rtro', 'RTRO'), ('wlby', 'WLBY'), ('gryphon', 'GRY'),
                    ('viper', 'VIPR'), ('odin', 'ODIN'), ('lazarus', 'LAZR'), ('zeus', 'ZEUS'),
                    ('fore', 'FORE'), ('auks', 'AUKS'), ('spot', 'SPOT'), ('aqua', 'AQUA'),
                    ('aris', 'ARIS'), ('ark', 'ARK'), ('lbra', 'LBRA'), ('lyra', 'LYRA'),
                    ('scor', 'SCOR'), ('gdt', 'GDT');
                """);

            Execute(_connection, "PRAGMA user_version = 13;");
            version = 13;
        }

        if (version < 14)
        {
            // client_id: the game's id for clients (Sunshine-style, changes with the cover).
            // client_key: its inputs (title, cover path, size, mtime); NULL means not computed yet.
            Execute(_connection,
                """
                ALTER TABLE games ADD COLUMN client_id INTEGER;
                ALTER TABLE games ADD COLUMN client_key TEXT;
                CREATE INDEX games_client_id ON games (client_id);
                """);

            Execute(_connection, "PRAGMA user_version = 14;");
            version = 14;
        }

        if (version < 15)
        {
            // arguments: added to launch_command. no_stream: a program started on the host, never streamed.
            // running_program: the one such program running now, so a restarted worker takes it back.
            Execute(_connection,
                """
                ALTER TABLE games ADD COLUMN arguments TEXT;
                ALTER TABLE games ADD COLUMN no_stream INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE running_program (
                    slot       INTEGER PRIMARY KEY CHECK (slot = 1),
                    game_id    INTEGER NOT NULL,
                    pid        INTEGER NOT NULL,
                    started_at TEXT    NOT NULL
                );
                """);

            Execute(_connection, "PRAGMA user_version = 15;");
            version = 15;
        }

        if (version < 16)
        {
            // One command may now back several tiles added by hand (other arguments, another name);
            // only scanned rows stay one per command, which the scan's upsert relies on.
            Execute(_connection,
                """
                BEGIN;
                CREATE TABLE games_new (
                    id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    source         TEXT    NOT NULL,
                    external_id    TEXT,
                    title          TEXT    NOT NULL,
                    launch_command TEXT    NOT NULL,
                    install_path   TEXT,
                    box_art_path   TEXT,
                    first_seen_at  TEXT    NOT NULL,
                    last_seen_at   TEXT    NOT NULL,
                    art_checked_at TEXT,
                    manual         INTEGER NOT NULL DEFAULT 0,
                    removed_at     TEXT,
                    art_manual     INTEGER NOT NULL DEFAULT 0,
                    pointer        INTEGER NOT NULL DEFAULT 0,
                    quality        INTEGER NOT NULL DEFAULT 2,
                    starting_card  INTEGER NOT NULL DEFAULT 1,
                    working_dir    TEXT,
                    client_id      INTEGER,
                    client_key     TEXT,
                    arguments      TEXT,
                    no_stream      INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO games_new (id, source, external_id, title, launch_command, install_path,
                    box_art_path, first_seen_at, last_seen_at, art_checked_at, manual, removed_at,
                    art_manual, pointer, quality, starting_card, working_dir, client_id, client_key,
                    arguments, no_stream)
                SELECT id, source, external_id, title, launch_command, install_path,
                    box_art_path, first_seen_at, last_seen_at, art_checked_at, manual, removed_at,
                    art_manual, pointer, quality, starting_card, working_dir, client_id, client_key,
                    arguments, no_stream
                FROM games;
                DROP TABLE games;
                ALTER TABLE games_new RENAME TO games;
                CREATE INDEX games_client_id ON games (client_id);
                CREATE UNIQUE INDEX games_scanned ON games (source, launch_command)
                    WHERE source <> 'by hand';
                PRAGMA user_version = 16;
                COMMIT;
                """);

            version = 16;
        }

        if (version < 17)
        {
            // The per-game pointer switch is gone: MouseKeys lets Windows decide, as with a mouse.
            // mouse_keys: the flags a stream replaced; a row still here at a start is a restore owed.
            Execute(_connection,
                """
                BEGIN;
                ALTER TABLE games DROP COLUMN pointer;
                CREATE TABLE mouse_keys (
                    flags INTEGER NOT NULL
                );
                PRAGMA user_version = 17;
                COMMIT;
                """);

            version = 17;
        }

        if (version < 18)
        {
            // Whether HDR was on before a stream switched it, per screen. Windows keeps the switch
            // across a restart, so a row still here at a start is a restore owed (see ScaleStore).
            Execute(_connection,
                """
                BEGIN;
                CREATE TABLE display_hdr (
                    device  TEXT    PRIMARY KEY,  -- \\.\DISPLAYn
                    enabled INTEGER NOT NULL      -- 1 when HDR was on and goes back on
                );
                PRAGMA user_version = 18;
                COMMIT;
                """);

            version = 18;
        }

        if (version < 19)
        {
            // autostart: minutes of idle after which a program without a stream starts by itself;
            // 0 is off, and at most one row has it on (GameLibrary.RecordAutostart).
            Execute(_connection,
                """
                BEGIN;
                ALTER TABLE games ADD COLUMN autostart INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 19;
                COMMIT;
                """);

            version = 19;
        }

        if (version < 20)
        {
            // The display mode a stream replaced. Unlike a DPI/HDR switch, this is not a single
            // number Windows can be asked for later: keep the whole original mode until it is back.
            Execute(_connection,
                """
                CREATE TABLE display_modes (
                    device         TEXT    PRIMARY KEY,
                    width          INTEGER NOT NULL,
                    height         INTEGER NOT NULL,
                    refresh_hz     INTEGER NOT NULL,
                    bits_per_pixel INTEGER NOT NULL
                );
                PRAGMA user_version = 20;
                """);

            version = 20;
        }

        Log.Info(from == version
            ? $"database {Path}, schema version {version}"
            : $"database {Path}, schema migrated from version {from} to {version}");
    }

    // Every statement runs under this. SQLite would serialise them, but the connection is one
    // object with one state, and two threads stepping through readers on it at once is a crash.
    internal object Gate { get; } = new();

    internal SqliteCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private int ScalarInt(string sql)
    {
        using var command = Command(sql);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (Gate)
        {
            _connection.Dispose();
        }
    }
}
