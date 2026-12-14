# Recall requirements

Recall is an MCP-native retrieval-augmented generation (RAG) server. Users manage a local knowledge base through a command-line interface (CLI). AI agents retrieve relevant content through the Model Context Protocol (MCP).

## Core workflow

1. A user selects a collection and supplies a folder of documents to the CLI.
2. Recall reads supported files and stores their content in its local database. Each collection can hold many documents.
3. An agent queries the collection through MCP. Recall searches the stored content, so the source folder can be offline during a query.
4. The user adds or edits files and supplies the local folder path to the CLI sync command.
5. Subsequent queries reflect the synchronized content. Until sync runs, agents can still query the previously stored version.

## Initial release

### Runtime and storage

- Implement Recall in C# and publish it as a NativeAOT CLI executable.
- Run under a standard user account without a container or administrator privileges.
- Ship an embedded database with Recall. Users must be able to store and query documents without installing or operating a separate database service.
- Persist collections and document content across process restarts. The CLI and MCP server must use the same stored data.

### Document management

The CLI must let users target a collection and perform the following operations.

| Operation | Expected behavior |
| --- | --- |
| List | Show stored documents with enough information to select one for an update or removal. |
| Add | Read a document and store its content in the collection. |
| Update | Replace the stored content of an existing document. |
| Remove | Remove the document from the collection and exclude it from subsequent queries. |
| Import folder | Read supported documents from a user-supplied folder into the collection. |
| Sync folder | Add new files and update changed documents. Repeating a sync with unchanged files must leave the collection unchanged. |

Identify documents by logical source and source-relative path. Keep absolute source locations out of storage. A sync uses a caller-supplied local path and scans one folder source. Keep missing documents searchable unless the user requests pruning and the scan succeeds.

Support sharing a single collection with another workspace and moving an entire workspace to another computer with its index and selected model. Search must work after transfer without the original source files or a network connection.

### MCP queries

**Queries must run entirely offline.** Recall must never attempt to connect to the internet while processing a query, even when a connection is available. All retrieval steps, including any query embedding or reranking, must run locally. Any required models and indexes must already be available locally.

- Provide an MCP server mode that communicates over standard input and output (stdio). Keep diagnostic messages off standard output.
- Expose a query tool that accepts a search request scoped to a collection and returns relevant stored content with source references.
- Keep results within the selected collection. Return an empty result when nothing matches.

The retrieval method remains open. Full-text search, embedding-based retrieval, and a combination of both are candidates. The chosen approach must work within the deployment constraints above.

## Acceptance scenario

1. Run the published CLI as a standard user on a machine without a container runtime or a separate database service.
2. Import two supported files into a collection. List the collection and verify both documents appear once.
3. With internet access disabled, start the MCP server and query for a distinctive passage. Verify the result identifies the correct source. Restore internet access and repeat the query while monitoring Recall's network activity. Verify that Recall makes no internet connection attempts.
4. Edit that passage in the source folder and add a third file. Verify the stored passage stays unchanged until sync.
5. Sync twice. Verify the collection contains three documents and the query returns the revised passage.
6. Remove a document through the CLI and restart the server. Verify the remaining documents are searchable and the removed document no longer appears.
7. Export the workspace and restore it into a fresh home with no source files and no network. Verify that model selection, search results and document IDs match. Supply a different local folder and verify that an unchanged sync preserves revisions.
8. Export one collection, import it into another populated workspace and verify that unrelated documents stay private and existing collections remain intact.

## Open decisions

- Which retrieval method best fits the target documents and deployment constraints?
- Which file formats should the first release support, and should folder imports include subfolders?
- How should users create and select collections, and how should an MCP client specify the collection to query?

## Future work

A web UI will let users browse collections, inspect stored documents, and manage the knowledge base. It is outside the initial release.
