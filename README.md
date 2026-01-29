# Copilot Demo - Database Assistant

A command-line database assistant powered by GitHub Copilot SDK that allows you to interact with SQL Server databases using natural language.

## Features

- **Natural Language Queries**: Ask questions in plain English and get SQL query results
- **SQL Server Integration**: Connects to Azure SQL or any SQL Server database
- **Query Caching**: Automatic caching of SELECT queries (10 min expiration, up to 100 entries)
- **Persistent Connection**: Maintains a single database connection for the session
- **Interactive Tools**: Execute queries, list tables, describe schemas, and preview data
- **Real-time Feedback**: Thinking spinner and query progress indicators

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [GitHub Copilot CLI](https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli) installed and authenticated
- A [GitHub Copilot subscription](https://github.com/features/copilot#pricing)
- A SQL Server or Azure SQL database

## Setup

1. **Install the GitHub Copilot CLI**
   
   Follow the [Copilot CLI installation guide](https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli) and verify it's available:
   ```bash
   copilot --version
   ```

2. **Clone the repository**
   ```bash
   git clone <repository-url>
   cd copilot-demo
   ```

3. **Configure the database connection**
   
   Copy the template configuration file:
   ```bash
   cp appsettings.template.json appsettings.json
   ```
   
   Edit `appsettings.json` with your database credentials:
   ```json
   {
     "ConnectionStrings": {
       "MarketDatabase": "Data Source=YOUR_SERVER;Initial Catalog=YOUR_DATABASE;User ID=YOUR_USER;Password=YOUR_PASSWORD;Encrypt=True;Connection Timeout=60;"
     },
     "DatabaseAssistant": {
       "DatabaseName": "your-database-name",
       "DatabaseType": "SQL Server",
       "SchemaDescription": "### SCHEMAS:\n- Add your schema descriptions here",
       "KeyTables": "### KEY TABLES:\n\n- Add your table definitions here",
       "QueryGuidelines": "- Add your database-specific query guidelines here"
     }
   }
   ```

4. **Restore dependencies**
   ```bash
   dotnet restore
   ```

5. **Run the application**
   ```bash
   dotnet run
   ```

## Usage

Once running, you can interact with the assistant using natural language:

```
You: What tables are in the database?
You: Show me the first 10 rows from Products
You: How many orders were placed last month?
You: clear cache
You: exit
```

### Available Commands

| Command | Description |
|---------|-------------|
| Natural language query | Ask any database-related question |
| `clear cache` | Clear the query cache for fresh data |
| `exit` | Exit the application |
| `Ctrl+C` | Cancel the current request |

### Built-in Tools

The assistant has access to these database tools:

- **execute_sql_query**: Run any SQL query
- **list_tables**: List all tables in the database
- **describe_table**: Get column details for a table
- **get_sample_data**: Preview rows from a table
- **clear_cache**: Clear the query cache
- **cache_status**: Check cache statistics

## Configuration

The `DatabaseAssistant` section in `appsettings.json` allows you to customize the assistant's behavior:

- **DatabaseName**: Display name for the database
- **DatabaseType**: Type of database (e.g., "SQL Server")
- **SchemaDescription**: Pre-defined schema information to reduce discovery queries
- **KeyTables**: Documentation of important tables and their columns
- **QueryGuidelines**: Database-specific query best practices

## How It Works

The GitHub Copilot SDK communicates with the Copilot CLI via JSON-RPC. The SDK manages the CLI process lifecycle automatically:

```
Your Application (.NET)
       ↓
  Copilot SDK Client
       ↓ JSON-RPC
  Copilot CLI (server mode)
```

## Project Structure

```
copilot-demo/
├── Program.cs                # Main application entry point
├── CopilotDemo.csproj        # .NET project file
├── CopilotDemo.sln           # Visual Studio solution
├── appsettings.json          # Configuration (not tracked in git)
└── appsettings.template.json # Configuration template
```

## Dependencies

- `GitHub.Copilot.SDK` - GitHub Copilot integration
- `Microsoft.Data.SqlClient` - SQL Server connectivity
- `Microsoft.Extensions.Configuration` - Configuration management

## Resources

- [GitHub Copilot SDK Repository](https://github.com/github/copilot-sdk)
- [SDK Getting Started Guide](https://github.com/github/copilot-sdk/blob/main/docs/getting-started.md)
- [.NET Cookbook Examples](https://github.com/github/copilot-sdk/blob/main/cookbook/dotnet/README.md)

## License

ISC
