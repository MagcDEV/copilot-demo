using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using GitHub.Copilot.SDK;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

// Load configuration from appsettings.json
var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
    .Build();

var connectionString = configuration.GetConnectionString("MarketDatabase") 
    ?? throw new InvalidOperationException("Connection string 'MarketDatabase' not found in appsettings.json");

// Connection pool - maintains a persistent connection for the session
SqlConnection? persistentConnection = null;
bool isInitialConnection = true;

async Task<SqlConnection> GetConnectionAsync()
{
    if (persistentConnection == null || persistentConnection.State != System.Data.ConnectionState.Open)
    {
        // Dispose old connection if exists
        if (persistentConnection != null)
        {
            await persistentConnection.DisposeAsync();
            Console.WriteLine("[Reconnecting to database...]");
        }
        
        persistentConnection = new SqlConnection(connectionString);
        await persistentConnection.OpenAsync();
        
        // Only show message for reconnections, not initial connection (handled separately)
        if (!isInitialConnection)
        {
            Console.WriteLine("[Database connection re-established]");
        }
        isInitialConnection = false;
    }
    return persistentConnection;
}

async Task CloseConnectionAsync()
{
    if (persistentConnection != null)
    {
        await persistentConnection.DisposeAsync();
        persistentConnection = null;
        Console.WriteLine("[Database connection closed]");
    }
}

// Cache configuration
var queryCache = new ConcurrentDictionary<string, (string Result, DateTime ExpiresAt)>();
const int CacheExpirationMinutes = 10;
const int MaxCacheEntries = 100;

// Cache helper methods
string GetCacheKey(string query) => query.Trim().ToUpperInvariant();

bool TryGetCachedResult(string query, out string? result)
{
    var key = GetCacheKey(query);
    if (queryCache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTime.UtcNow)
    {
        result = entry.Result;
        return true;
    }
    result = null;
    return false;
}

void CacheResult(string query, string result)
{
    // Only cache SELECT queries
    if (!query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        return;
    
    // Evict expired entries if cache is getting full
    if (queryCache.Count >= MaxCacheEntries)
    {
        var expiredKeys = queryCache
            .Where(kvp => kvp.Value.ExpiresAt <= DateTime.UtcNow)
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var key in expiredKeys)
            queryCache.TryRemove(key, out _);
    }
    
    var cacheKey = GetCacheKey(query);
    queryCache[cacheKey] = (result, DateTime.UtcNow.AddMinutes(CacheExpirationMinutes));
}

void ClearCache()
{
    queryCache.Clear();
    Console.WriteLine("[Cache cleared]");
}

// Build system message from configuration (database-agnostic)
string BuildSystemMessage(IConfiguration config)
{
    var dbConfig = config.GetSection("DatabaseAssistant");
    var databaseName = dbConfig["DatabaseName"] ?? "the connected database";
    var databaseType = dbConfig["DatabaseType"] ?? "SQL";
    var schemaDescription = dbConfig["SchemaDescription"] ?? "";
    var keyTables = dbConfig["KeyTables"] ?? "";
    var queryGuidelines = dbConfig["QueryGuidelines"] ?? "";

    var sb = new StringBuilder();
    
    // Base instruction - database agnostic
    sb.AppendLine($"You are a helpful database assistant connected to the {databaseName} {databaseType} database.");
    sb.AppendLine();

    // Add schema reference if configured
    if (!string.IsNullOrWhiteSpace(schemaDescription) || !string.IsNullOrWhiteSpace(keyTables))
    {
        sb.AppendLine("## DATABASE SCHEMA REFERENCE (use this knowledge - no need to query for structure!)");
        sb.AppendLine();
        
        if (!string.IsNullOrWhiteSpace(schemaDescription))
        {
            sb.AppendLine(schemaDescription);
            sb.AppendLine();
        }
        
        if (!string.IsNullOrWhiteSpace(keyTables))
        {
            sb.AppendLine(keyTables);
            sb.AppendLine();
        }
    }

    // Tools section - always present
    sb.AppendLine("""
        ## TOOLS AVAILABLE:
        - execute_sql_query: Run any SQL query
        - list_tables: List all tables (use only if you need to verify)
        - describe_table: Get column details (use only for tables not listed above)
        - get_sample_data: Preview rows from a table
        """);
    sb.AppendLine();

    // Guidelines section
    sb.AppendLine("## GUIDELINES:");
    sb.AppendLine("- Use the schema knowledge above - don't query for table structure unless exploring unknown tables");
    
    if (!string.IsNullOrWhiteSpace(queryGuidelines))
    {
        sb.AppendLine(queryGuidelines);
    }
    
    sb.AppendLine("- Be careful with UPDATE/DELETE - confirm with user first");
    sb.AppendLine();

    // Critical output rules - always present (these are the core behavior rules)
    sb.AppendLine("""
        ## CRITICAL OUTPUT RULES:
        - Query results are AUTOMATICALLY displayed to the user in the console
        - When a tool returns "DONE", output NOTHING - no text, no summary, no acknowledgment
        - DO NOT say "Done", "Here are the results", "I found X rows", or ANY other text after successful queries
        - The user already sees the results - ANY response from you is redundant and wastes time
        - Only respond with text if there was an ERROR or if NO results were found
        - If no results: say "No results found."
        - If error: briefly explain what went wrong
        - For successful queries: STAY SILENT
        """);

    return sb.ToString();
}

// Cancellation support
var requestCts = new CancellationTokenSource();

// Thinking spinner
var spinnerChars = new[] { '⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏' };
var spinnerIndex = 0;
var isThinking = false;
var thinkingStartTime = DateTime.UtcNow;
var hasReceivedResponse = false;
Timer? spinnerTimer = null;

void StartThinkingSpinner()
{
    isThinking = true;
    hasReceivedResponse = false;
    thinkingStartTime = DateTime.UtcNow;
    spinnerIndex = 0;
    
    spinnerTimer = new Timer(_ =>
    {
        if (isThinking && !hasReceivedResponse)
        {
            var elapsed = (DateTime.UtcNow - thinkingStartTime).TotalSeconds;
            Console.Write($"\r{spinnerChars[spinnerIndex++ % spinnerChars.Length]} Thinking... ({elapsed:F0}s) ");
        }
    }, null, 0, 100);
}

void StopThinkingSpinner(bool clearLine = true)
{
    isThinking = false;
    spinnerTimer?.Dispose();
    spinnerTimer = null;
    
    if (clearLine)
    {
        Console.Write("\r" + new string(' ', 30) + "\r"); // Clear the spinner line
    }
}

void OnFirstResponse()
{
    if (!hasReceivedResponse)
    {
        hasReceivedResponse = true;
        StopThinkingSpinner();
        Console.Write("Assistant: ");
    }
}

// Database query progress tracking
Timer? dbQueryTimer = null;
bool isQueryRunning = false;

void StartDbQueryProgress(string queryPreview)
{
    isQueryRunning = true;
    var queryStart = DateTime.UtcNow;
    var shortQuery = queryPreview.Length > 50 ? queryPreview[..47] + "..." : queryPreview;
    shortQuery = shortQuery.Replace("\n", " ").Replace("\r", "");
    
    Console.WriteLine($"\n   [⚡ Executing query...]");
    
    dbQueryTimer = new Timer(_ =>
    {
        if (isQueryRunning)
        {
            var elapsed = (DateTime.UtcNow - queryStart).TotalSeconds;
            if (elapsed >= 5) // Only show elapsed time if query takes more than 5 seconds
            {
                Console.Write($"\r   [⏱️ Query running... {elapsed:F0}s]   ");
            }
        }
    }, null, 5000, 1000); // Start after 5s, update every 1s
}

void StopDbQueryProgress(int rowCount, double elapsedMs)
{
    isQueryRunning = false;
    dbQueryTimer?.Dispose();
    dbQueryTimer = null;
    
    if (elapsedMs >= 1000) // Only show timing for queries that took 1s+
    {
        Console.WriteLine($"\r   [✓ Query completed: {rowCount} rows in {elapsedMs / 1000:F1}s]");
    }
    else
    {
        Console.WriteLine($"\r   [✓ Query completed: {rowCount} rows]");
    }
}

void PrintQueryResults(string results)
{
    // Print results directly to console with nice formatting
    Console.WriteLine("\n   ┌─── Query Results ───");
    foreach (var line in results.Split('\n'))
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            Console.WriteLine($"   │ {line}");
        }
    }
    Console.WriteLine("   └─────────────────────\n");
}

void StopDbQueryProgressWithError(string error)
{
    isQueryRunning = false;
    dbQueryTimer?.Dispose();
    dbQueryTimer = null;
    Console.WriteLine($"\r   [✗ Query failed: {error}]                    ");
}

// Database helper functions
async Task<string> ExecuteQueryAsync(string query, bool useCache = true)
{
    // Check cache first for SELECT queries
    if (useCache && TryGetCachedResult(query, out var cachedResult))
    {
        Console.WriteLine("\n   [📋 FROM CACHE]");
        PrintQueryResults(cachedResult!);
        return "DONE";
    }
    
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    StartDbQueryProgress(query);
    
    try
    {
        var connection = await GetConnectionAsync();
        await using var command = new SqlCommand(query, connection);
        command.CommandTimeout = 60;
        
        await using var reader = await command.ExecuteReaderAsync();
        
        var result = new StringBuilder();
        var columns = new List<string>();
        
        // Get column names
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }
        result.AppendLine(string.Join(" | ", columns));
        result.AppendLine(new string('-', columns.Count * 15));
        
        // Get rows (limit to 100 for safety)
        int rowCount = 0;
        while (await reader.ReadAsync() && rowCount < 100)
        {
            var values = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.IsDBNull(i) ? "NULL" : reader.GetValue(i)?.ToString() ?? "NULL";
                // Truncate long values
                if (value.Length > 50) value = value[..47] + "...";
                values.Add(value);
            }
            result.AppendLine(string.Join(" | ", values));
            rowCount++;
        }
        
        stopwatch.Stop();
        StopDbQueryProgress(rowCount, stopwatch.ElapsedMilliseconds);
        
        result.AppendLine($"\n({rowCount} rows returned)");
        var resultString = result.ToString();
        
        // Print results directly to console for immediate feedback
        PrintQueryResults(resultString);
        
        // Cache the result
        if (useCache)
        {
            CacheResult(query, resultString);
        }
        
        // Return minimal response - user already saw the results in console
        return "DONE";
    }
    catch (Exception ex)
    {
        stopwatch.Stop();
        StopDbQueryProgressWithError(ex.Message.Length > 50 ? ex.Message[..47] + "..." : ex.Message);
        return $"Error executing query: {ex.Message}";
    }
}

async Task<string> GetTablesAsync()
{
    const string query = @"
        SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE 
        FROM INFORMATION_SCHEMA.TABLES 
        ORDER BY TABLE_SCHEMA, TABLE_NAME";
    return await ExecuteQueryAsync(query);
}

async Task<string> DescribeTableAsync(string tableName)
{
    // Handle schema.table format - extract just the table name for INFORMATION_SCHEMA query
    string schemaFilter = "";
    string tableNameOnly = tableName;
    
    if (tableName.Contains('.'))
    {
        var parts = tableName.Split('.', 2);
        schemaFilter = $"AND c.TABLE_SCHEMA = '{parts[0].Replace("'", "''")}'";
        tableNameOnly = parts[1];
    }
    
    var query = $@"
        SELECT 
            c.TABLE_SCHEMA,
            c.COLUMN_NAME,
            c.DATA_TYPE,
            c.CHARACTER_MAXIMUM_LENGTH,
            c.IS_NULLABLE,
            c.COLUMN_DEFAULT
        FROM INFORMATION_SCHEMA.COLUMNS c
        WHERE c.TABLE_NAME = '{tableNameOnly.Replace("'", "''")}'
        {schemaFilter}
        ORDER BY c.ORDINAL_POSITION";
    return await ExecuteQueryAsync(query);
}

async Task<string> GetSampleDataAsync(string tableName, int rowCount = 10)
{
    // Handle schema.table format properly
    string formattedTableName;
    if (tableName.Contains('.'))
    {
        var parts = tableName.Split('.', 2);
        formattedTableName = $"[{parts[0].Replace("]", "]]")}].[{parts[1].Replace("]", "]]")}]";
    }
    else
    {
        formattedTableName = $"[{tableName.Replace("]", "]]")}]";
    }
    
    var query = $"SELECT TOP {rowCount} * FROM {formattedTableName}";
    return await ExecuteQueryAsync(query);
}

// Create the Copilot client with custom tools
await using var client = new CopilotClient();
await using var session = await client.CreateSessionAsync(new SessionConfig
{
    Model = "gpt-5-mini", // Cheaper model - try "gpt-4o-mini", "gpt-4.1-mini", or "gpt-4.1-nano" if this doesn't work
    //Model = "grok-code-fast-1", // Cheaper model - try "gpt-4o-mini", "gpt-4.1-mini", or "gpt-4.1-nano" if this doesn't work
    // Model = "gpt-5.1-codex-mini", // Cheaper model - try "gpt-4o-mini", "gpt-4.1-mini", or "gpt-4.1-nano" if this doesn't work
    Streaming = true,
    Tools =
    [
        AIFunctionFactory.Create(
            async ([Description("SQL query to execute against the database")] string query) => 
                await ExecuteQueryAsync(query),
            "execute_sql_query",
            "Execute a SQL query against the database and return the results. Use this for SELECT, INSERT, UPDATE, DELETE queries."),
        
        AIFunctionFactory.Create(
            async () => await GetTablesAsync(),
            "list_tables",
            "List all tables in the database with their schema and type"),
        
        AIFunctionFactory.Create(
            async ([Description("Name of the table to describe")] string tableName) => 
                await DescribeTableAsync(tableName),
            "describe_table",
            "Get the column definitions for a specific table including data types and nullability"),
        
        AIFunctionFactory.Create(
            async ([Description("Name of the table")] string tableName, 
                   [Description("Number of rows to return (default 10)")] int rowCount) => 
                await GetSampleDataAsync(tableName, rowCount > 0 ? rowCount : 10),
            "get_sample_data",
            "Get sample rows from a table to see what data it contains"),
        
        AIFunctionFactory.Create(
            () => 
            {
                ClearCache();
                return "Cache cleared successfully. Next queries will fetch fresh data from the database.";
            },
            "clear_cache",
            "Clear the query cache to force fresh data retrieval from the database"),
        
        AIFunctionFactory.Create(
            () => $"Cache contains {queryCache.Count} entries. Max entries: {MaxCacheEntries}. Expiration: {CacheExpirationMinutes} minutes.",
            "cache_status",
            "Get the current status of the query cache including entry count and settings")
    ],
    SystemMessage = new SystemMessageConfig
    {
        Content = BuildSystemMessage(configuration)
    }
});

// Listen for response chunks
session.On(ev =>
{
    if (ev is AssistantMessageDeltaEvent deltaEvent)
    {
        OnFirstResponse();
        Console.Write(deltaEvent.Data.DeltaContent);
    }
    if (ev is ToolExecutionStartEvent toolStartEvent)
    {
        OnFirstResponse();
        Console.WriteLine($"\n[Calling: {toolStartEvent.Data.ToolName}]");
    }
    if (ev is ToolExecutionCompleteEvent toolCompleteEvent)
    {
        var status = toolCompleteEvent.Data.Success ? "✓" : "✗";
        Console.WriteLine($"[{status} Complete]");
    }
    if (ev is SessionErrorEvent errorEvent)
    {
        StopThinkingSpinner();
        Console.WriteLine($"\n[Error: {errorEvent.Data.Message}]");
    }
    if (ev is SessionIdleEvent)
    {
        StopThinkingSpinner(clearLine: false);
        Console.WriteLine();
    }
});

// Handle Ctrl+C to cancel current operation
Console.CancelKeyPress += (sender, e) =>
{
    if (isThinking)
    {
        e.Cancel = true; // Don't exit the app, just cancel the current request
        requestCts.Cancel();
        StopThinkingSpinner();
        Console.WriteLine("\n[Request cancelled by user]");
    }
};

Console.WriteLine("🗄️  Database Assistant");
Console.WriteLine("   Server: market-dev-cvx.database.windows.net");
Console.WriteLine("   Database: market-dev-cvx");
Console.Write("   Connecting to database...");

// Initialize database connection at startup
try
{
    await GetConnectionAsync();
    Console.WriteLine(" ✓ Ready!");
}
catch (Exception ex)
{
    Console.WriteLine($" ✗ Failed!");
    Console.WriteLine($"   Error: {ex.Message}");
    Console.WriteLine("   The app will attempt to reconnect on first query.\n");
}

Console.WriteLine($"   Cache: {CacheExpirationMinutes} min expiration, max {MaxCacheEntries} entries");
Console.WriteLine("   Press Ctrl+C to cancel a request | 'exit' to quit | 'clear cache' to reset");
Console.WriteLine("   Try: 'What tables are in the database?' or 'Show me the first 10 rows from [table]'\n");

try
{
    while (true)
    {
        Console.Write("You: ");
        var input = Console.ReadLine();

        if (string.IsNullOrEmpty(input) || input.Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            break;
        }
        
        // Handle direct cache clear command
        if (input.Equals("clear cache", StringComparison.OrdinalIgnoreCase))
        {
            ClearCache();
            continue;
        }

        // Reset cancellation token for new request
        requestCts = new CancellationTokenSource();
        
        // Start thinking spinner
        StartThinkingSpinner();
        
        try
        {
            await session.SendAndWaitAsync(new MessageOptions { Prompt = input }, TimeSpan.FromSeconds(90));
            Console.WriteLine("\n");
        }
        catch (OperationCanceledException)
        {
            // Already handled by Ctrl+C handler
        }
        catch (TimeoutException)
        {
            StopThinkingSpinner();
            Console.WriteLine("\n[Request timed out after 90 seconds. Try a simpler query.]");
        }
        catch (Exception ex)
        {
            StopThinkingSpinner();
            Console.WriteLine($"\n[Error: {ex.Message}]");
        }
        finally
        {
            StopThinkingSpinner(clearLine: false);
        }
    }
}
finally
{
    // Clean up the persistent database connection
    await CloseConnectionAsync();
}