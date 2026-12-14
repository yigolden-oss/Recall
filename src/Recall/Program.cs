using System.CommandLine;

var root = new RootCommand("Recall — local document search and MCP server");
return await root.Parse(args).InvokeAsync();
