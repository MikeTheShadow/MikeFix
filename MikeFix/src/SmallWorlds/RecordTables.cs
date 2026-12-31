using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Tables that SQLite reads through us ("virtual tables"): chunk, mapchunk and mapregion as the game's own world has them, answered by the store of an open small world. They belong to one connection
/// and are in no file. SQLite calls the functions below from native code, where an exception would end the game, so each of them catches everything and answers with an error of SQLite.
/// </summary>
internal static unsafe class RecordTables
{
    const int Ok = 0, Error = 1, PositionColumn = 0;
    /// <summary>How the question was understood: one place, from a place on, and whether the content is wanted as well.</summary>
    const int OnePlace = 1, FromPlace = 2, WithData = 4;
    /// <summary>sqlite3_index_info has had its form of today since then.</summary>
    const int OldestSqlite = 3_010_000;

    static readonly string[] names = ["chunk", "mapchunk", "mapregion"];

    /// <summary>Windows and macOS find a file with other capitals as well.</summary>
    public static StringComparer Files => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>The worlds that are open, by the file they are in. A connection only knows the file: it can outlive the world, and a new one may have been opened since.</summary>
    static readonly ConcurrentDictionary<string, WorldStore> open = new(Files);

    public static void Add(WorldStore store) => open[store.Path] = store;
    public static void Remove(WorldStore store) => ((ICollection<KeyValuePair<string, WorldStore>>)open).Remove(new(store.Path, store));

    /// <summary>For tests: before a record is read.</summary>
    internal static Action? Reading;

    // ---- what SQLite is given and gives

    [StructLayout(LayoutKind.Sequential)]
    struct Module
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<nint, nint, int, byte**, Table**, byte**, int> Create, Connect;
        public delegate* unmanaged[Cdecl]<Table*, IndexInfo*, int> BestIndex;
        public delegate* unmanaged[Cdecl]<Table*, int> Disconnect, Destroy;
        public delegate* unmanaged[Cdecl]<Table*, Cursor**, int> Open;
        public delegate* unmanaged[Cdecl]<Cursor*, int> Close;
        public delegate* unmanaged[Cdecl]<Cursor*, int, byte*, int, nint*, int> Filter;
        public delegate* unmanaged[Cdecl]<Cursor*, int> Next, Eof;
        public delegate* unmanaged[Cdecl]<Cursor*, nint, int, int> Column;
        public delegate* unmanaged[Cdecl]<Cursor*, long*, int> RowId;
        /// <summary>Everything that writes, and what later versions of SQLite have added. Empty means that it can't be done.</summary>
        public fixed long NotThere[16];
    }

    /// <summary>The first three belong to SQLite.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Table { public nint Module; public int References; public byte* Message; public nint Ours; }

    [StructLayout(LayoutKind.Sequential)]
    struct Cursor { public Table* Table; public nint Ours; }

    [StructLayout(LayoutKind.Sequential)]
    struct Constraint { public int Column; public byte Operator, Usable; public int Offset; }

    [StructLayout(LayoutKind.Sequential)]
    struct Order { public int Column; public byte Descending; }

    [StructLayout(LayoutKind.Sequential)]
    struct Usage { public int Argument; public byte Omit; }

    [StructLayout(LayoutKind.Sequential)]
    struct IndexInfo
    {
        public int Constraints; public Constraint* Constraint;
        public int Orders; public Order* Order;
        public Usage* Usage;
        public int Number; public byte* Text; public int FreeText, Ordered;
        public double Cost; public long Rows; public int Flags; public ulong ColumnsUsed;
    }

    sealed class Library
    {
        public readonly delegate* unmanaged[Cdecl]<nint, byte*, Module*, nint, int> CreateModule;
        public readonly delegate* unmanaged[Cdecl]<nint, byte*, int> Declare;
        public readonly delegate* unmanaged[Cdecl]<nint, long> ValueNumber;
        public readonly delegate* unmanaged[Cdecl]<nint, long, void> ResultNumber;
        public readonly delegate* unmanaged[Cdecl]<nint, byte*, int, nint, void> ResultBlob;
        public readonly delegate* unmanaged[Cdecl]<nint, int, void> ResultEmpty;
        public readonly delegate* unmanaged[Cdecl]<nint, byte*, int, void> ResultError;
        public readonly delegate* unmanaged[Cdecl]<int, void*> Allocate;
        public readonly delegate* unmanaged[Cdecl]<void*, void> Free;
        /// <summary>Never given back: SQLite may ask as long as any connection is there.</summary>
        public readonly Module* Module;

        public Library()
        {
            // The very library the game's connections are in. A second copy of it would not know them.
            if (raw.sqlite3_libversion_number() < OldestSqlite) throw new NotSupportedException($"SQLite {raw.sqlite3_libversion().utf8_to_string()} is too old");
            nint library = LogFlush.Sqlite() ?? throw new DllNotFoundException("SQLite was not found");
            nint At(string name) => NativeLibrary.GetExport(library, name);
            if (((delegate* unmanaged[Cdecl]<int>)At("sqlite3_libversion_number"))() != raw.sqlite3_libversion_number()) throw new DllNotFoundException("another SQLite was found");
            CreateModule = (delegate* unmanaged[Cdecl]<nint, byte*, Module*, nint, int>)At("sqlite3_create_module");
            Declare = (delegate* unmanaged[Cdecl]<nint, byte*, int>)At("sqlite3_declare_vtab");
            ValueNumber = (delegate* unmanaged[Cdecl]<nint, long>)At("sqlite3_value_int64");
            ResultNumber = (delegate* unmanaged[Cdecl]<nint, long, void>)At("sqlite3_result_int64");
            ResultBlob = (delegate* unmanaged[Cdecl]<nint, byte*, int, nint, void>)At("sqlite3_result_blob");
            ResultEmpty = (delegate* unmanaged[Cdecl]<nint, int, void>)At("sqlite3_result_zeroblob");
            ResultError = (delegate* unmanaged[Cdecl]<nint, byte*, int, void>)At("sqlite3_result_error");
            Allocate = (delegate* unmanaged[Cdecl]<int, void*>)At("sqlite3_malloc");
            Free = (delegate* unmanaged[Cdecl]<void*, void>)At("sqlite3_free");
            Module = (Module*)NativeMemory.AllocZeroed((nuint)sizeof(Module));
            Module->Create = Module->Connect = &Connect;
            Module->BestIndex = &BestIndex;
            Module->Disconnect = Module->Destroy = &Disconnect;
            Module->Open = &Open;
            Module->Close = &Close;
            Module->Filter = &Filter;
            Module->Next = &Next;
            Module->Eof = &Eof;
            Module->Column = &Column;
            Module->RowId = &RowId;
        }
    }

    static readonly Lazy<Library> lazy = new(() => new Library());
    static Library Sqlite => lazy.Value;

    /// <summary>What is behind one table of one connection. SQLite never uses a connection on two threads at once.</summary>
    sealed class Records(RecordKind kind, string path)
    {
        public RecordKind Kind => kind;
        long[]? listed;
        (WorldStore? store, long steps, int unsaved) asOf;

        public WorldStore Store => open.TryGetValue(path, out var store) ? store : throw new ObjectDisposedException(null, "The world has been closed");

        public byte[]? Read(long position)
        {
            Reading?.Invoke();
            return Store.Read(kind, position);
        }

        /// <summary>All places in their order. Somebody who asks page by page gets the same list again, until something is saved.</summary>
        public long[] All()
        {
            var store = Store;
            var now = (store, store.Steps, store.Unsaved);
            if (listed != null && asOf == now) return listed;
            long[] all = [.. store.Positions(kind)];
            Array.Sort(all);
            (listed, asOf) = (all, now);
            return all;
        }
    }

    /// <summary>One question that is being answered.</summary>
    sealed class Answer(Records records)
    {
        long[] places = [];
        int at;
        bool withData;
        byte[]? data;

        public bool AtEnd => at >= places.Length;
        public long Position => places[at];

        public void Ask(int number, long place)
        {
            withData = (number & WithData) != 0;
            (at, data) = (0, null);
            if ((number & OnePlace) != 0)
            {
                bool there = withData ? (data = records.Read(place)) != null : records.Store.Exists(records.Kind, place);
                places = there ? [place] : [];
                return;
            }
            places = records.All();
            if ((number & FromPlace) != 0)
            {
                at = Array.BinarySearch(places, place);
                if (at < 0) at = ~at;
            }
            SkipDeleted();
        }

        public void Next()
        {
            at++;
            SkipDeleted();
        }

        /// <summary>What was deleted since the list was made isn't there any more.</summary>
        void SkipDeleted()
        {
            data = null;
            if (!withData) return;
            while (at < places.Length && (data = records.Read(places[at])) == null) at++;
        }

        public byte[]? Data => data ??= records.Read(Position);
    }

    // ---- making them

    /// <summary>Gives a connection the three tables. SQLite looks at them before those of the file, which stay locked.</summary>
    /// <param name="path">The open world</param>
    public static void GiveTo(SqliteConnection connection, string path)
    {
        // It has been here before and was kept by its pool.
        if (Run(connection, "select 1 from temp.sqlite_master where name='mapregion' and sql like '%mf_records%'") != null) return;
        nint db = connection.Handle!.DangerousGetHandle();
        int result;
        fixed (byte* name = "mf_records\0"u8) result = Sqlite.CreateModule(db, name, Sqlite.Module, 0);
        if (result != Ok) throw new InvalidOperationException($"SQLite doesn't take the tables ({result})");
        // As one word that needs no quotes, whatever is in the path.
        string word = "p" + Convert.ToHexString(Encoding.UTF8.GetBytes(path));
        for (int kind = 0; kind < names.Length; kind++) Run(connection, $"create virtual table if not exists temp.{names[kind]} using mf_records({kind},{word})");
    }

    static object? Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    // ---- what SQLite calls

    static T Of<T>(nint handle) where T : class => (T)GCHandle.FromIntPtr(handle).Target!;

    static byte* Text(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        byte* copy = (byte*)Sqlite.Allocate(bytes.Length + 1);
        if (copy == null) return null;
        Marshal.Copy(bytes, 0, (nint)copy, bytes.Length);
        copy[bytes.Length] = 0;
        return copy;
    }

    /// <summary>Whoever asked gets the reason as an exception of SQLite.</summary>
    static int Failed(Table* table, Exception e)
    {
        try
        {
            if (table->Message != null) Sqlite.Free(table->Message);
            table->Message = null;
            table->Message = Text("The small world: " + e.Message);
        }
        catch (Exception) { }
        return Error;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Connect(nint db, nint nothing, int count, byte** arguments, Table** made, byte** message)
    {
        try
        {
            // The first three are always there. Somebody else could make such a table by hand.
            if (count != 5) return Error;
            int result;
            // Declared like the game's own.
            fixed (byte* table = "create table x(position integer primary key, data blob)\0"u8) result = Sqlite.Declare(db, table);
            if (result != Ok) return result;
            var kind = (RecordKind)int.Parse(Marshal.PtrToStringUTF8((nint)arguments[3])!);
            string path = Encoding.UTF8.GetString(Convert.FromHexString(Marshal.PtrToStringUTF8((nint)arguments[4])![1..]));
            var ours = GCHandle.Alloc(new Records(kind, path));
            var one = (Table*)NativeMemory.AllocZeroed((nuint)sizeof(Table));
            one->Ours = GCHandle.ToIntPtr(ours);
            *made = one;
            return Ok;
        }
        catch (Exception e)
        {
            try { *message = Text(e.Message); }
            catch (Exception) { }
            return Error;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Disconnect(Table* table)
    {
        try
        {
            GCHandle.FromIntPtr(table->Ours).Free();
            NativeMemory.Free(table);
            return Ok;
        }
        catch (Exception) { return Error; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int BestIndex(Table* table, IndexInfo* info)
    {
        const byte Equal = 2, Greater = 4, GreaterOrEqual = 32;
        int one = -1, from = -1;
        for (int i = 0; i < info->Constraints; i++)
        {
            var constraint = info->Constraint[i];
            // Column -1 is the rowid, which is the position as well.
            if (constraint.Usable == 0 || constraint.Column > 0) continue;
            if (constraint.Operator == Equal) one = i;
            else if (constraint.Operator is Greater or GreaterOrEqual) from = i;
        }
        // SQLite still compares the values itself, so a place too many does no harm.
        if (one >= 0)
        {
            info->Usage[one].Argument = 1;
            (info->Number, info->Cost, info->Rows, info->Flags) = (OnePlace, 1, 1, 1);
        }
        else if (from >= 0)
        {
            info->Usage[from].Argument = 1;
            (info->Number, info->Cost, info->Rows) = (FromPlace, 1e5, 100_000);
        }
        else (info->Number, info->Cost, info->Rows) = (0, 1e6, 1_000_000);
        if ((info->ColumnsUsed & 2) != 0) info->Number |= WithData;
        if (info->Orders == 1 && info->Order[0].Column <= 0 && info->Order[0].Descending == 0) info->Ordered = 1;
        return Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Open(Table* table, Cursor** made)
    {
        try
        {
            var ours = GCHandle.Alloc(new Answer(Of<Records>(table->Ours)));
            var one = (Cursor*)NativeMemory.AllocZeroed((nuint)sizeof(Cursor));
            one->Ours = GCHandle.ToIntPtr(ours);
            *made = one;
            return Ok;
        }
        catch (Exception e) { return Failed(table, e); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Close(Cursor* cursor)
    {
        try
        {
            GCHandle.FromIntPtr(cursor->Ours).Free();
            NativeMemory.Free(cursor);
            return Ok;
        }
        catch (Exception) { return Error; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Filter(Cursor* cursor, int number, byte* text, int count, nint* values)
    {
        try
        {
            Of<Answer>(cursor->Ours).Ask(number, count > 0 ? Sqlite.ValueNumber(values[0]) : 0);
            return Ok;
        }
        catch (Exception e) { return Failed(cursor->Table, e); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Next(Cursor* cursor)
    {
        try
        {
            Of<Answer>(cursor->Ours).Next();
            return Ok;
        }
        catch (Exception e) { return Failed(cursor->Table, e); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Eof(Cursor* cursor)
    {
        try { return Of<Answer>(cursor->Ours).AtEnd ? 1 : 0; }
        catch (Exception) { return 1; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Column(Cursor* cursor, nint result, int column)
    {
        try
        {
            var answer = Of<Answer>(cursor->Ours);
            if (column == PositionColumn) Sqlite.ResultNumber(result, answer.Position);
            else if (answer.Data is { } data)
            {
                // Without an address it would become null instead of empty.
                if (data.Length == 0) Sqlite.ResultEmpty(result, 0);
                // -1: SQLite makes a copy at once.
                else fixed (byte* first = data) Sqlite.ResultBlob(result, first, data.Length, -1);
            }
            return Ok;
        }
        catch (Exception e)
        {
            try
            {
                byte[] text = Encoding.UTF8.GetBytes("The small world: " + e.Message);
                fixed (byte* first = text) Sqlite.ResultError(result, first, text.Length);
            }
            catch (Exception) { }
            return Error;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int RowId(Cursor* cursor, long* position)
    {
        try
        {
            *position = Of<Answer>(cursor->Ours).Position;
            return Ok;
        }
        catch (Exception e) { return Failed(cursor->Table, e); }
    }
}
