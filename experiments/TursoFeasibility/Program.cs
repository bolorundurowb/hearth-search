using System.Data.Common;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Turso.Data.Sqlite;

const int writers = 4;
const int readers = 2;
const int batches = 40;
const int rowsPerBatch = 100;
string path = Path.Combine(Path.GetTempPath(), $"hearth-turso-{Guid.NewGuid():N}.db");
string connectionString = $"Data Source={path};Pooling=False";

Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}");
Console.WriteLine($"Temporary database: {path}");
Console.WriteLine($"Workers: {writers} writers, {readers} readers; {batches} batches of {rowsPerBatch} rows per writer");
using var connection = Open();
Console.WriteLine($"Engine: {Scalar(connection, "SELECT sqlite_version()")}");
Console.WriteLine($"Journal: {Scalar(connection, "PRAGMA journal_mode=mvcc")}");
Execute(connection, "CREATE TABLE documents (id TEXT PRIMARY KEY, version INTEGER NOT NULL, body TEXT NOT NULL)");
Execute(connection, "CREATE TABLE index_changes (id TEXT PRIMARY KEY, document_id TEXT NOT NULL, version INTEGER NOT NULL)");
using (var command = connection.CreateCommand())
{
    var method = command.GetType().GetMethod("ExecuteNonQueryAsync", [typeof(CancellationToken)]);
    Console.WriteLine($"ExecuteNonQueryAsync declaring type: {method?.DeclaringType?.FullName}");
    command.CommandText = "SELECT 1";
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try { await command.ExecuteScalarAsync(cancellation.Token); throw new InvalidOperationException("Pre-cancelled command ran"); }
    catch (OperationCanceledException) { Console.WriteLine("Pre-cancellation: passed"); }
    command.CommandText = "WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM seq WHERE x<1000000) SELECT sum(x) FROM seq";
    using var during = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
    var call = Stopwatch.StartNew();
    Task<object?> pending = command.ExecuteScalarAsync(during.Token);
    Console.WriteLine($"Local async invocation returned after {call.Elapsed.TotalMilliseconds:F1}ms; completed={pending.IsCompleted}");
    try { Console.WriteLine($"Local async result: {await pending}; cancellation requested={during.IsCancellationRequested}; elapsed={call.Elapsed.TotalMilliseconds:F1}ms"); }
    catch (OperationCanceledException) { Console.WriteLine($"In-flight cancellation observed after {call.Elapsed.TotalMilliseconds:F1}ms"); }
}

using (var rollback = connection.BeginTransaction())
{
    WritePair(connection, rollback, "rollback", "test");
    rollback.Rollback();
}
Require(Count(connection, "documents") == 0 && Count(connection, "index_changes") == 0, "Rollback left data");
using (var first = connection.BeginTransaction()) { WritePair(connection, first, "retry", "test"); first.Commit(); }
using (var retry = connection.BeginTransaction()) { WritePair(connection, retry, "retry", "test"); retry.Commit(); }
Require(Count(connection, "documents") == 1 && Count(connection, "index_changes") == 1, "Lost acknowledgement replay duplicated rows");
Console.WriteLine("Rollback and committed replay: passed");

var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
var readLatencies = new System.Collections.Concurrent.ConcurrentBag<double>();
int retries = 0;
using var ready = new Barrier(writers + readers);
using var stop = new CancellationTokenSource();
var elapsed = Stopwatch.StartNew();
Task[] writeTasks = Enumerable.Range(0, writers).Select(worker => Task.Factory.StartNew(() =>
{
    ready.SignalAndWait();
    for (int batch = 0; batch < batches; batch++)
    {
        var timer = Stopwatch.StartNew();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var db = Open();
                Execute(db, "BEGIN CONCURRENT");
                for (int row = 0; row < rowsPerBatch; row++)
                    WritePair(db, null, $"{worker}-{batch}-{row}", new string('x', 1024));
                Execute(db, "COMMIT");
                latencies.Add(timer.Elapsed.TotalMilliseconds);
                break;
            }
            catch (DbException exception) when (attempt < 12 && IsConflict(exception))
            {
                Interlocked.Increment(ref retries);
                Thread.Sleep(Math.Min(200, 5 * (attempt + 1)));
            }
            catch (Exception exception) { errors.Add(exception.ToString()); break; }
        }
    }
}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
Task[] readTasks = Enumerable.Range(0, readers).Select(reader => Task.Factory.StartNew(() =>
{
    using var db = Open();
    ready.SignalAndWait();
    while (!stop.IsCancellationRequested)
    {
        try
        {
            var timer = Stopwatch.StartNew();
            _ = Scalar(db, "SELECT COUNT(*) FROM documents d JOIN index_changes e ON d.id=e.document_id");
            readLatencies.Add(timer.Elapsed.TotalMilliseconds);
        }
        catch (DbException exception) when (IsConflict(exception)) { Interlocked.Increment(ref retries); }
        catch (Exception exception) { errors.Add(exception.ToString()); break; }
        Thread.Sleep(5);
    }
}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
try { await Task.WhenAll(writeTasks); }
finally { stop.Cancel(); await Task.WhenAll(readTasks); }
elapsed.Stop();
long documents = Count(connection, "documents");
long events = Count(connection, "index_changes");
int expected = writers * batches * rowsPerBatch + 1;
Console.WriteLine($"Rows: {documents} documents, {events} events; expected {expected}; retries {retries}; errors {errors.Count}");
Console.WriteLine($"Elapsed {elapsed.Elapsed.TotalSeconds:F3}s, documents/s {(documents - 1) / elapsed.Elapsed.TotalSeconds:F1}; private bytes {Process.GetCurrentProcess().PrivateMemorySize64}");
Report("Write batch", latencies); Report("Read", readLatencies);
foreach (string error in errors.Take(5)) Console.WriteLine(error);
Require(documents == expected && events == expected && errors.IsEmpty, "Concurrent workload did not complete correctly");
Require(Convert.ToInt64(Scalar(connection, "SELECT COUNT(*) FROM documents d JOIN index_changes e ON d.id=e.document_id")) == expected, "Document/outbox mismatch");
Console.WriteLine("Concurrent workload: passed");
connection.Close();
foreach (string suffix in new[] { "", "-wal", "-shm", "-journal", "-mvcc" }) File.Delete(path + suffix);

SqliteConnection Open()
{
    var db = new SqliteConnection(connectionString);
    db.Open();
    return db;
}
static bool IsConflict(DbException e) => e.Message.Contains("busy", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("locked", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase);
static void WritePair(DbConnection db, DbTransaction? tx, string id, string body)
{
    Execute(db, "INSERT INTO documents VALUES ($id, 1, $body) ON CONFLICT(id) DO NOTHING", tx, ("$id", id), ("$body", body));
    Execute(db, "INSERT INTO index_changes VALUES ($id, $id, 1) ON CONFLICT(id) DO NOTHING", tx, ("$id", id));
}
static void Execute(DbConnection db, string sql, DbTransaction? tx = null, params (string Name, object Value)[] parameters)
{
    using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    cmd.Transaction = tx;
    foreach (var (name, value) in parameters)
    {
        var parameter = cmd.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; cmd.Parameters.Add(parameter);
    }
    cmd.ExecuteNonQuery();
}
static object? Scalar(DbConnection db, string sql) { using var cmd = db.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar(); }
static long Count(DbConnection db, string table) => Convert.ToInt64(Scalar(db, $"SELECT COUNT(*) FROM {table}"));
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void Report(string name, IEnumerable<double> samples)
{
    double[] sorted = samples.Order().ToArray();
    if (sorted.Length == 0) { Console.WriteLine($"{name}: no samples"); return; }
    double Percentile(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
    Console.WriteLine($"{name}: n={sorted.Length}, p50={Percentile(.5):F3}ms, p95={Percentile(.95):F3}ms, p99={Percentile(.99):F3}ms");
}
