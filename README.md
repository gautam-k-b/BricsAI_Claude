# BricsAI Automation Stack for BricsCAD

BricsAI is a local automation stack for BricsCAD proofing workflows, consumable two ways:

- **BricsAI.McpServer** — an MCP server consumed from Claude Code or Claude Desktop over stdio, using your Claude subscription instead of a metered API key.
- **BricsAI.Overlay** — a standalone WPF desktop app with its own 4-agent pipeline (Surveyor, Mapper, Executor, Validator) that calls the Anthropic API directly with your own key.

Both share the same BricsCAD COM automation layer (version-specific plugin DLLs), the same local SQLite knowledge store, and the same in-memory mock CAD backend for development without a running BricsCAD instance.

## Quick Documents

- User guide: User_Guide.md
- Release history: RELEASE_NOTES.md

## Current Architecture

```text
Claude Code / Claude Desktop          BricsAI.Overlay (WPF)
          |                                    |
          | MCP stdio                          | Anthropic API (direct)
          v                                    v
BricsAI.McpServer                     Surveyor -> Mapper -> MappingReview -> Executor -> Validator
(Host + Tool Surface + Prompt Surface)         |
          |                                    |
          | STA COM bridge                     | (WPF UI thread is already STA)
          v                                    v
                    ComClient -> PluginManager
                              |
                              v
        BricsAI.Plugins.V15Tools / BricsAI.Plugins.V19Tools
                              |
                              v
                  BricsCAD ActiveDocument (V15/V19)
                  -- or -- BricsAI.Core.Mock (BRICSAI_MOCK_CAD=1)
```

### Key Runtime Components

- BricsAI.McpServer
  - Hosts MCP over stdio
  - Exposes tools and prompts from assembly
  - Forces COM execution through a dedicated STA thread
- BricsAI.Overlay
  - WPF chat UI driving the same COM/plugin layer directly (no MCP hop)
  - Multi-agent pipeline: SurveyorAgent, MapperAgent, MappingReviewAgent, ExecutorAgent, ValidatorAgent
  - Tabular mapping review always shown before proofing — even when all layers are already DB-known — so no proofing ever starts without human approval
  - Phase 1 name classification batches at 40 layers per LLM call to avoid token-limit failures on large drawings
  - INCLUDE auto-excludes all other rows; EXCLUDE auto-includes all other rows; INCLUDE_EXCLUDE for explicit combined decisions; HIGH_CONFIDENCE_ONLY for one-shot bulk decision by confidence level
  - Mid-review commands (MEMORIZE, ABORT, QUESTION, ACTION) work at any time without interrupting the table state
  - Buttons and input field lock during active processing; unlock automatically when the table review is waiting for input
- BricsAI.Core
  - IToolPlugin contract
  - KnowledgeService — SQLite-backed persistent mappings and rules (see Knowledge Store Behavior below)
  - LoggerService for transaction and MCP usage logs
  - Mock — in-memory mock BricsCAD/AutoCAD COM surface, shared by both apps via `BRICSAI_MOCK_CAD=1`
- BricsAI.Plugins.V15Tools
  - BricsCAD V15 command implementations
- BricsAI.Plugins.V19Tools
  - BricsCAD V19 command implementations

## Main MCP Tool Groups

### Layer tools

- list_layers (excludes frozen layers — see Frozen Layer Handling below)
- apply_layer_mappings
- rename_unmapped_layers_to_deleted
- delete_layers_by_prefix
- erase_entities_on_layer
- lock_booth_layers
- unlock_layers_by_prefix
- poll_layer_semantics
- get_layer_geometry
- export_layer_snapshot
- learn_layer_mapping
- isolate_layers / show_layer / hide_layer / show_all_layers

### Geometry tools

- prepare_geometry
- select_booth_boxes
- select_empty_booths
- count_empty_booths
- select_building_lines
- select_columns
- select_utilities
- explode_entities_by_type
- delete_non_standard_entities
- set_block_grouped_booths (opt-in, drawing-specific; see below)
- move_to_booth_layer (move a layer's booth shapes/text to a booth layer; reviewer-explicit)
- crop_to_area (erase everything outside a box drawn on the `CropArea` layer; dry run by default)

**Geometry preparation behaviour:**
- POINT and 3DFACE entities are deleted upfront before the explosion loop — they cannot be exploded and carry no useful geometry. HATCH and ATTDEF entities are deleted only if they are still present after the loop has stalled (i.e. they could not be exploded any further).
- All other non-standard entity types (HATCH, unknown block types, etc.) are attempted for explosion each pass.
- `explode_entities_by_type` counts entities before and after each attempt; if the count does not decrease, the type is skipped immediately instead of exhausting all retry passes.
- Any other entity that still could not be exploded is **left in the drawing** (never auto-erased) and reported by type in a `WARNING:` note. ValidatorAgent treats this as a partial failure and surfaces it to the user. Removing such leftovers is a separate, explicit request (`delete_non_standard_entities`).
- Layer 0 is never wiped and the current layer (CLAYER) is not changed.
- `prepare_geometry` returns `"All complex entities were successfully exploded."` on a clean run, or `"WARNING: N entities could not be exploded after N passes and were LEFT IN THE DRAWING (<types>)..."` when some remain.

**Crop to building area (`crop_to_area`):** draw a closed rectangle/polygon (rotation allowed) around the building on a layer named `CropArea`, then call `crop_to_area` (layer `CropArea`, `apply=false` for a dry run that only counts, `apply=true` to erase). Entities fully outside the polygon are erased; entities inside or crossing the edge are kept whole; the box itself is kept; locked/frozen layers are skipped. The Claude Code skill `bricsai-crop` guides this (creates the layer, asks you to draw the box, waits for your confirmation) and is offered as the last step of `bricsai-proofing`. Plugin command: `NET:CROP_TO_AREA:<layer>:DRYRUN|APPLY`. In the Overlay use the **✂ Crop to Building Area** sidebar button: it creates/selects `CropArea`, you draw the box in BricsCAD, then **Preview** (dry run) and **Apply** (fresh dry run, confirmation, erase; UNDO reverts); **Cancel crop** leaves the drawing untouched.

**Block-grouped booths mode (opt-in, off by default):** for drawings where booth outlines are joined inside block references and use non-standard layer names (e.g. SEMICON Japan `01_一般` / `一般`). Enable with the Overlay checkbox, `set_block_grouped_booths(true)`, or `BRICSAI_BLOCK_GROUPED_BOOTHS=1`. When on: explode restores block contents from layer 0 to the block's layer and keeps closed heavy polylines intact; then `BoothProposer` separates booth boxes / booth numbers / small rectangles / other content into `Proposed_BoothOutline`, `Proposed_BoothNumber`, `Proposed_Column`, `Proposed_Building` (nothing is deleted; the two booth layers are locked and never exploded). The grid then suggests the real `Expo_*` layers. `run_full_proofing` accepts `boothMoves='src>Expo_BoothOutline:shapes;src2>Expo_BoothNumber:text'` for explicit moves.

### Proofing tools

- run_full_proofing (optional skipPrepareGeometry=true after a pre-analysis explode_with_booth_lock; BricsAI.Overlay's Executor agent triggers the same deterministic sequence via the `NET:RUN_FULL_PROOFING` pseudo-command instead of hand-assembling every step in its prompt)
- clean_deleted_layers

### Memory tools

- get_learned_mappings
- unlearn_layer_mapping (removes a learned mapping; MCP equivalent of "None" in the Overlay grid)
- get_layers_for_review (complete review list: learned + new layers, nothing skipped)
- set_mapping_review_filter / clear_mapping_review_filter (apply only the user-approved mappings)
- get_unmapped_layers
- learn_rule

## New Geometry and Snapshot Capabilities

### get_layer_geometry

Returns entity-level JSON for a specific layer and supports pagination:

- offset: zero-based start index
- maxEntities: page size (1-1000)
- response includes TotalCount, ReturnedCount, Truncated, NextOffset

Use this when poll_layer_semantics is not enough for ambiguous mapping decisions.

### export_layer_snapshot

Exports a visual snapshot for a layer into a temp folder and returns file metadata including the path.

- Request format supports common values such as BMP, PNG, JPG
- If requested format is unavailable in host CAD export path, the server falls back to BMP

## Knowledge Store Behavior

Persistent mapping/rule memory is stored in a local SQLite database, **shared between BricsAI.McpServer and BricsAI.Overlay** — a mapping learned in one app is immediately visible in the other.

- Default location: `%LOCALAPPDATA%\BricsAI\agent_knowledge.db`
- Override: set `BRICSAI_KNOWLEDGE_DIR` to point either app at a different directory (mainly used for test/mock runs)
- Two tables: `layer_mappings` (upserted by `source_layer`, indexed — no full-file scan needed) and `free_form_rules` (free-form behavioral rules like "always run X before Y")
- `agent_knowledge.db` at the **solution root** is a checked-in starter/seed copy — it is never read or written by either app at runtime. On a new machine, manually copy it to `%LOCALAPPDATA%\BricsAI\agent_knowledge.db` before first run to seed a fresh install with the accumulated mapping history instead of starting empty.
- `KnowledgeService.GetFreeFormRules()` returns only the free-form rules (not the full mapping history) for callers that just need behavioral guidance without paying the token cost of dumping every learned mapping into a prompt — layer mappings are applied deterministically via `apply_layer_mappings` / `NET:APPLY_LAYER_MAPPINGS` and don't need to be restated to the model.

## Usage Logging and Token Estimates

Each MCP action now logs usage metadata with timestamp:

- action type (NET or RAW)
- command/action text
- active CAD file name/path
- input and output character counts
- estimated input and output tokens
- elapsed milliseconds

Important: token values are estimates, not provider billing tokens.

Log file location:

- BricsAI.McpServer/bin/<Configuration>/net9.0-windows/transaction_log.txt

Usage entries are written with source MCP:USAGE.

## Setup and Run

### Prerequisites

- BricsCAD V15 or V19 running locally
- .NET 9 SDK
- Claude Code or Claude Desktop

### Build

```powershell
dotnet build BricsAI.sln -c Release
```

### Run MCP server manually

```powershell
dotnet run --project .\BricsAI.McpServer\BricsAI.McpServer.csproj
```

### Add to Claude Code (local scope in current project)

```powershell
claude mcp add --scope local --transport stdio bricsai -- "C:\Users\gbhowmik\Documents\BricsAI_Claude_v3.3.0\BricsAI.McpServer\bin\Release\net9.0-windows\BricsAI.McpServer.exe"
```

Check status:

```powershell
claude mcp get bricsai
```

### Run BricsAI.Overlay instead

Set your Anthropic API key in `BricsAI.Overlay\appsettings.json` (`Anthropic.ApiKey` — gitignored, never commit a real key), then run:

```powershell
dotnet run --project .\BricsAI.Overlay\BricsAI.Overlay.csproj
```

### Develop/test without a running BricsCAD instance

Both apps support an in-memory mock CAD backend seeded with a representative drawing (standard A2Z layers, a few vendor layers, booth outlines with one intentionally missing a number). Set the environment variable before launch:

```powershell
$env:BRICSAI_MOCK_CAD = "1"
dotnet run --project .\BricsAI.Overlay\BricsAI.Overlay.csproj
```

Real API calls still happen (mock mode only replaces the BricsCAD COM layer), so agent responses and token usage are real.

## Recommended End User Flow

1. Run read-only preflight summary
2. Auto-classify unmapped layers
3. Escalate ambiguous layers with get_layer_geometry paging
4. Apply approved/high-confidence mappings
5. Run run_full_proofing
6. Run post-proofing QA
7. Optionally export layer snapshots for visual review
8. Optionally run clean_deleted_layers only on explicit approval

## BricsAI.Overlay Behaviour (v3.11.0)

- **LLM connection is mandatory.** `BaseAgent` throws `LlmUnavailableException` for a missing/invalid key, network failure, rate limit or bad model (messages built in `AnthropicRuntime.DescribeFailure`). The view model stops the run and reports the reason; it never continues with empty or guessed AI output. A connectivity check also runs at startup.
- **Intent gate.** Typed messages go through `IntentAgent` (one LLM call) which returns `FULL_PROOFING`, `CAD_TASK` or `CHAT`. Chat (greetings, small talk, unrelated or negated requests such as "don't proof this yet") is answered in the chat pane without touching BricsCAD. Quick-action buttons and the resume-after-review call skip the gate; the Run Full AI Proofing button always counts as full proofing.
- **Mapping review grid is proofing-only.** It appears only for `FULL_PROOFING`. It lists every non-frozen layer except `0`, `Defpoints`, the four booth layers and the other standard `Expo_` layers, including layers that already have a learned mapping (pre-selected, High confidence).
- **Grid controls.** Per-row checkbox (header = select all), per-row Target Layer drop-down (`None`, `Expo_Building`, `Expo_Column`, `Expo_View2`, `Expo_Markings`, `Expo_NES`, `Expo_ImageMarkings`; the AI suggestion is pre-selected), **Apply selected & proceed** / **Cancel** buttons. Typed include/exclude/confirm/cancel/remember commands still work.
- **Review-scoped apply.** After the review, `KnowledgeService.SetApplyFilter` limits `NET:APPLY_LAYER_MAPPINGS` (via `GetLayerMappingsForApply`) to the approved rows, so learned mappings for unticked / `None` layers are not applied silently. `None` also deletes the stored mapping (`KnowledgeService.RemoveMapping`).
- **"Map X to Y" during review** updates the pending row as well as the knowledge base.

## Frozen Layer Handling

Frozen layers are treated as fully hands-off across both apps:

- `list_layers` / `GET_LAYERS` never lists them, so they're never proposed for mapping
- `rename_unmapped_layers_to_deleted` and `unlock_layers_by_prefix` skip them
- The startup "unlock everything except protected booth layers" pass never unlocks a frozen layer
- Geometry/selection tools (`prepare_geometry`, `apply_layer_mappings`, `select_*`) already exclude frozen-layer entities natively via BricsCAD's own `ssget`/`SelectionSets.Select` behavior — no extra filtering needed there

## Troubleshooting

### Build fails with MSB3021/MSB3027 file lock

Cause: running BricsAI.McpServer or BricsAI.Overlay processes lock exe or plugin DLLs in bin/Debug.

Fix:

```powershell
Get-Process BricsAI.McpServer,BricsAI.Overlay -ErrorAction SilentlyContinue | Stop-Process -Force
dotnet build BricsAI.sln
```

### MCP connected but CAD actions fail

- Ensure BricsCAD is open with an active document
- Ensure server is not running in mock mode unless intentional
- Restart Claude MCP session after rebuilding binaries

### BricsAI.Overlay: agent responses look empty or proofing does nothing

If the AI service is unreachable the Overlay now says so explicitly ("Cannot reach the AI service") instead of continuing; check `Anthropic:ApiKey` / `Model` / `ApiUrl` in `appsettings.json` next to the exe (the copy in `bin` is the one read at run time).

Make sure you're on a build that includes the `AnthropicRuntime` response-parsing fix (v3.5.0+) — earlier builds silently discarded every Claude response due to an SDK content-block extraction bug, while still consuming real API tokens.
