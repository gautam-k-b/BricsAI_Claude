---
description: Crop the active BricsCAD drawing to the building area. Creates the CropArea layer, asks the user to draw a closed box around the building, waits for their confirmation, then erases everything outside the box via the bricsai MCP server (crop_to_area). ALWAYS use this skill when the user asks to "crop", "crop the building area", "crop the drawing", "delete everything outside the building", "remove objects outside the box" or "use CropArea". Also invoked from the bricsai-proofing skill (Phase 9, last step).
---

# BricsAI Crop-to-Building-Area

Goal: remove every entity lying completely OUTSIDE a box the user draws around the building. Entities inside or
crossing the box edge are kept whole (not trimmed). The tool is `crop_to_area` (bricsai MCP).

Never erase anything until the user has confirmed that the box is drawn. Never call `crop_to_area` with
`apply=true` before the box exists and has been verified.

## Step 1 - Check the CropArea layer

1. Call `list_layers` and look for `CropArea`.
2. If it exists, call `get_layer_geometry` with layer `CropArea` and see whether it already holds a closed polyline.
   - Closed polyline found: tell the user ("CropArea already has a box ...") and ask whether to use it as is
     or redraw it. If they say use it, go to Step 4.
   - Layer exists but is empty: continue with Step 3 (no need to create it again).
3. If it does not exist, ask:

   "The layer **CropArea** does not exist yet. Shall I create it? (yes / no)"

   Stop and wait. On "no" / cancel, stop the skill (when called from proofing, the proofing run is simply complete).

## Step 2 - Create the layer (after the user says yes)

Call `send_raw_command` with:

`(if (not (tblsearch "LAYER" "CropArea")) (command "_.-LAYER" "_M" "CropArea" ""))`

(`_M` creates the layer and makes it current, so the box lands on it.) Then verify with `list_layers` that
`CropArea` exists. If it does not, report the failure and stop.

## Step 3 - Ask for the box

Tell the user, in these words or close to them:

"Layer **CropArea** is created and current. Please draw a **closed rectangle (or closed polyline)** around the
building on that layer - RECTANG works, or PLINE with Close. It may be rotated. Everything fully outside it will be
erased, so save a copy of the drawing first if you want a backup. Tell me when the box is drawn (e.g. 'done',
'yes go ahead', 'confirmed')."

Stop and wait. Do not poll the drawing.

## Step 4 - Verify, then crop

Treat any affirmative human reply as confirmation: "yes", "done", "go ahead", "yes go ahead", "confirmed", "ok",
"proceed", "drawn", or similar. Treat "cancel", "stop", "no", "abort" as cancellation (change nothing).

1. Call `get_layer_geometry` for `CropArea`. It must contain at least one closed polyline (`Closed: true`).
   If not, say what you found (empty layer / open polyline / only other entity types) and ask the user to fix it
   and confirm again. Do not crop.
2. Call `crop_to_area` with `layer="CropArea"` and `apply=false` (dry run, changes nothing). Show the counts in one
   line: total entities, outside (to be erased), inside/crossing (kept).
   - Safety check: if the dry run aborts, or more than 60% of all entities would be erased, or the polygon area is
     tiny compared with the drawing, STOP and ask the user to confirm the box really is right. Do not apply.
   - Otherwise continue straight on: the user already confirmed.
3. Call `crop_to_area` with `layer="CropArea"` and `apply=true`.
4. Report: entities erased, entities remaining, and any note about entities that stayed because their layers are
   locked or frozen. Tell the user the CropArea box itself was kept (they can delete it), and that the current layer
   is still CropArea (switch it back if needed).

## Rules

- Entities crossing the box edge are kept whole. Say so if the user expects trimming.
- Locked/frozen layers are skipped by the erase (booth output layers are normally locked). If the user wants those
  cleared too, ask which layers to unlock; never unlock on your own.
- This is an explicit, user-requested deletion; it is separate from the "explode never deletes" rule.
- If `crop_to_area` is not in the tool list, tell the user the bricsai MCP server needs `/mcp` reconnect.
