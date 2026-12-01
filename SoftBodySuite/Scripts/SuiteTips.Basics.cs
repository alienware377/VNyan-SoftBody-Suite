using System.Collections.Generic;

namespace SoftBodySuite
{
    public static partial class SuiteTips
    {
        static void AddBasics(Dictionary<string, string> d)
        {
            // ---- header and footer ----
            d["Toggle_Enabled"] = "Master switch for the whole plugin. On: the jiggle effects run on the avatar. Off: every effect lets go, the avatar shows its original mesh again and nothing is calculated. Saved straight away.";
            d["Button_Save"] = "Writes your setup to softfleshfield.json. Brush strokes, sliders, ticks, new regions and colliders are only kept once you press it. Undo, Blur, Clear, Normalize, loading a preset and the On switch save by themselves.";
            d["Button_Reload"] = "Throws away everything since your last Save, reads softfleshfield.json again and re-fits the avatar (short pause). The undo history is cleared. Your presets are not touched.";

            // ---- overall jiggle ----
            d["Sec_Overall jiggle (all stages)"] = "Two master knobs for the whole jiggle at once. 1 on both = your tuned look, so these never change your tuning, they only scale it.";
            d["Slider_jigstrength"] = "How big all the jiggle is, in every stage and on the clothes riding it. 1 = your tuned look, 0.5 = the same motion at half size, 0 = the body stays still. It cannot go above 1. Timing stays the same. Works together with: Jiggle level (Wobble, Motion), the per-stage size this scales down.";
            d["Slider_jigsettle"] = "How long the jiggle keeps going after you stop moving. 1 = your tuned look. Lower: bounces and ripples die down faster (0.5 = about half the time, 0.1 = ten times faster). Wobble, Jell-o and Squish listen, the Field stage does not. Works together with: Damping (Wobble, Motion), the normal fade this speeds up.";

            // ---- mesh and region ----
            d["Sec_Mesh & Region"] = "Pick the mesh and the painted patch (region) you are editing. Nothing jiggles until a mesh is enabled and a region has paint on it.";
            d["Dropdown_Mesh"] = "Which skinned mesh of the avatar to work on (body, outfit pieces). A dot in front of a name means the effects are switched on for it. Picking only selects it; press Enable squish on mesh to start.";
            d["Button_EnableMesh"] = "Switches the jiggle effects on for the mesh picked above. A first region is made if it has none. Then paint it. Short pause while it re-fits. Press Save to keep it.";
            d["Button_DisableMesh"] = "Stops every effect on the picked mesh and shows the original again. Its regions and paint stay in your settings, so Enable squish on mesh brings it back as it was.";
            d["Dropdown_Region"] = "A region is one painted patch with its own settings, for example 'left breast'. Pick which one to edit: its paint, colliders and stage sliders all follow this choice.";
            d["Button_AddRegion"] = "Adds a new empty region to the picked mesh and selects it. Paint it or use Pick vertex groups to fill it. The mesh must be enabled first. Press Save to keep it.";
            d["Button_RemoveRegion"] = "Deletes the selected region with its paint, colliders and settings. No question asked and Undo cannot bring it back. Reload does, as long as you have not saved.";
            d["Toggle_RegionEnabled"] = "Turns this region on or off in every stage without deleting it. Off: it stops jiggling but keeps its paint and settings. Other regions carry on. Takes effect after a short re-fit.";
            d["Input_RegionName"] = "The region's name. Type a new one and press Enter. Names also decide which region gets filled when you copy regions to other meshes: same name, same region.";

            d["Sec_Mesh & Region/Region settings presets"] = "Save one region's tuning and reuse it on other regions or meshes. Paint and colliders never travel with it, so it is safe to apply anywhere.";
            d["Dropdown_RegPreset"] = "Saved tunings for one region: its Wobble, Jell-o, Squish and Field settings together. Pick one, then press Apply here. Kept in softfleshfield.regionpresets.json.";
            d["Input_RegPresetName"] = "Name for a new region preset. Leave it empty to overwrite the preset picked in the list above.";
            d["Button_RegPresetSave"] = "Saves the selected region's settings under the typed name (or over the picked preset). Not saved: paint, colliders, picked ripple points and the name. Written to disk at once.";
            d["Button_RegPresetApply"] = "Puts the picked preset's settings onto the selected region, including its 'Gravity only when the parent bone leaves rest' tick. Paint, colliders, name and Ref bone stay. Undo reverts it.";
            d["Button_RegPresetDelete"] = "Deletes the picked region preset for good, no question asked. Regions that already used it keep their settings.";
            d["Dropdown_CopyRegion"] = "Another region, on any mesh, to copy settings from. Shown as 'mesh / region'. Nothing happens until you press Copy here.";
            d["Button_CopyRegion"] = "Copies every stage setting of the region picked on the left into the selected region. Paint, colliders and name stay. Undo reverts it. Handy to start a second region from a tuned one.";

            // ---- weight painting ----
            d["Sec_Weight painting"] = "Decides where on the body the effects work. No paint = fixed skin, red = full effect. The gravity switch and Ref bone at the bottom belong to the selected region too.";
            d["Toggle_Paint"] = "Paint on the avatar with the left mouse button. Hold it to build up weight under the brush; the effect catches up about a second after you let go. Needs a mesh and region selected, and the mouse off this window. Starts off every session.";
            d["Toggle_Overlay"] = "Shows the selected region's paint as colours instead of the body's textures: dark blue = none, then cyan, green, yellow, red = full. Comes on by itself with Paint mode. Off: the normal skin shows again.";
            d["Button_PaintAdd"] = "The brush adds weight where you paint. This is the default. Weight keeps building while you hold the mouse down.";
            d["Button_PaintSub"] = "The brush takes weight away where you paint. Spots that reach zero drop out of the region.";
            d["Button_Undo"] = "Steps back your last paint stroke or weight tool, or your last slider change (up to 40 steps). Same as Ctrl+Z while this window is open.";
            d["Button_Redo"] = "Brings back what Undo took away. Same as Ctrl+Shift+Z. Any new change clears the steps waiting to be redone.";
            d["Button_BlurWeights"] = "Smooths this region's paint. Each click spreads weight about one step outward and softens hard edges, so there are fewer sharp creases at the border. The strongest spots get a little weaker. Click again for more. Undo works.";
            d["Slider_radius"] = "Size of the brush, measured from its centre, in metres on the avatar. 0.05 = a 5 cm radius. Bigger paints fast, smaller is for detail. Ranges from 5 mm to 30 cm.";
            d["Slider_strength"] = "How fast weight builds while you hold the mouse. At 0.35 the middle of the brush reaches full in about a third of a second, at 1 in about an eighth. The brush edge gets less. Lower = finer control.";
            d["Slider_overlayop"] = "How solid the paint colours look. 1 = solid, lower = more see-through. You only see it while Show overlay is on.";
            d["Toggle_GroupChildren"] = "When picking vertex groups, a ticked bone also takes in every bone below it that skins this mesh (a thigh also brings knee and shin). Off: only the bone itself. Used by Pick vertex groups and by the bone-group way of copying regions.";
            d["Slider_groupthr"] = "How strongly a spot of skin must hang on a bone to join the region when you pick bones. It is measured against the strongest spot of each ticked bone, so weak helper bones count like strong ones. Higher: smaller, tighter region. Lower: wider. Default 0.25.";
            d["Button_PickGroups"] = "Opens a list of the mesh's bones. Tick some and press Select: the region is replaced by the skin area those bones control. A quick start for a region, then fine-tune with the brush. Undo works.";
            d["Button_ClearWeights"] = "Erases all paint of the selected region at once. The region stays, but nothing jiggles there until you paint again. Undo brings the paint back.";
            d["Button_ApplyMulti"] = "Opens a window to copy this region, or all regions of the mesh, onto other meshes such as clothes. It copies paint, colliders and the Wobble, Jell-o and Squish settings, and switches those meshes on. A same-named region there is overwritten. Saves at once.";
            d["Button_NormalizeWeights"] = "Raises this region's paint so its strongest spot is 100% (red) and keeps the shape. Use it when a region barely moves at any setting, for example after picking weak helper bones. Undo works.";
            d["Toggle_GravityPose"] = "On: gravity only pulls the jiggle down once the Ref bone has turned away from its starting pose (full at about 45 degrees), so standing still nothing sags. Off: gravity always pulls. Wobble and Squish use it, Jell-o and Field do not. Works together with: Gravity level (Wobble, Gravity), which sets how hard it pulls.";
            d["Dropdown_RefBone"] = "The bone that tells gravity when the body has tilted or bent. Auto takes the parent of the bone that holds most of this region's paint (for a breast, the chest above it). Pick another if gravity starts at the wrong moment. Only matters while 'Gravity only when the parent bone leaves rest' is on.";

            // ---- colliders ----
            d["Sec_Colliders"] = "Shapes that push the soft flesh away: arms, hands, fingers. Each region has its own list. Jell-o, Squish and Field use them, Wobble does not collide. Works together with: Squish level (Squish, Contact squish), which has nothing to dent without one.";
            d["Dropdown_ColMesh"] = "A whole mesh to use as a collider. '(all meshes)' takes every mesh of the avatar. It is reduced to capsules on the arm, elbow, wrist, hand, finger and shoulder bones only. Pick one, then press + Add next to it.";
            d["Button_AddMeshCol"] = "Adds the mesh picked on the left as a collider of the selected region, so flesh gives way where arms and hands press. The size box sets the gap kept (empty = 1.5 cm). Short pause while it re-fits. Press Save to keep it.";
            d["Dropdown_ColBonePick"] = "Pick any bone of the avatar to put a ball-shaped collider on it, for example a hand or a prop bone. Then press + Add on this row.";
            d["Input_ColRadius"] = "Size for the next collider, in metres (0.015 = 1.5 cm). Bone ball: its radius, 0.05 = 5 cm. Mesh collider: the gap kept between it and the skin, 0.004 to 0.1. Empty = 1.5 cm for both.";
            d["Button_AddCollider"] = "Adds a ball collider on the bone picked on the left, with the size typed in the box, to the selected region. Press Save to keep it. Press Show / hide colliders (F10) to see it.";
            d["Dropdown_Collider"] = "The selected region's colliders. Mesh ones show as [mesh] and the mesh name, bone ones by bone name, each with its size r in metres. Pick one here to remove it.";
            d["Button_RemoveCollider"] = "Removes the collider picked in the list. No question asked and Undo does not bring it back. Press Save to keep the change.";
            d["Button_ShowCol"] = "Shows or hides see-through shapes for every active collider (same as F10), so you can see where hands and arms push. Costs some fps while on: it also turns Squish async physics off and starts extra debug logging.";

            // ---- performance and native bones ----
            d["Sec_Performance and native bones"] = "Ways to make the physics lighter, and to stop the avatar's own spring bones from fighting it. Try the Frame-rate savers before cutting Substeps, and judge the look by eye.";
            d["Sec_Performance and native bones/Substeps per stage"] = "How finely each frame is cut into smaller physics steps. More steps are steadier and cost more fps, fewer are lighter and can look rougher. Default 2 each.";
            d["Slider_wob_substeps"] = "Physics steps Wobble takes per frame (1 to 8). More: steadier springs, cost grows about in proportion. Fewer: lighter, but quick or stiff jiggle can look rougher and move a little differently. Works together with: Wobble: half-rate physics (Frame-rate savers).";
            d["Slider_jel_substeps"] = "Physics steps Jell-o takes per frame (1 to 8). More: steadier, cost grows about in proportion. Fewer: lighter, but the wobble can feel a little different. Works together with: Solver iterations (Jell-o, Advanced solver), which is repeated inside every step.";
            d["Slider_sq_substeps"] = "Physics steps Squish takes per frame (1 to 8). More: steadier dents, cost grows about in proportion. Fewer: lighter, but quick presses can look rougher. Works together with: Squish: half-rate physics (Frame-rate savers).";
            d["Sec_Performance and native bones/Frame-rate savers"] = "Cheaper physics for slower PCs, one set of switches per stage. Half-rate and half-rate + smooth blend replace each other. Async can go with either. They only matter for stages that are on.";
            d["Toggle_wob_HalfRate"] = "Wobble works out its physics every second frame and holds the result in between, which roughly halves its cost. The body still follows animation every frame. Very quick jiggle can look a little steppy. Ticking it unticks the smooth blend.";
            d["Toggle_wob_HalfRateLerp"] = "Like half-rate, but the in-between frames show a blend of the last two results instead of a repeat. Smoother at the same saving, with a hair of extra delay. Ticking it unticks plain half-rate.";
            d["Toggle_wob_AsyncSim"] = "Wobble's physics runs on another CPU thread, so the main frame loses almost all its cost. Price: the jiggle shows one frame late. Can go together with half-rate. If it hits an error it falls back to normal by itself.";
            d["Toggle_jel_HalfRate"] = "Jell-o works out its physics every second frame and holds the result in between, roughly halving its cost. The clothes riding it hold too. Quick wobble can look a little steppy. Ticking it unticks the smooth blend.";
            d["Toggle_jel_HalfRateLerp"] = "Like half-rate, but held frames show a blend of the last two Jell-o results instead of a repeat. Smoother at the same saving, with a hair of extra delay. Ticking it unticks plain half-rate. Jell-o has no async option.";
            d["Toggle_sq_HalfRate"] = "Squish works out its physics every second frame and holds the result in between, roughly halving its cost. The body still follows animation every frame. Quick presses can look a little steppy. Ticking it unticks the smooth blend.";
            d["Toggle_sq_HalfRateLerp"] = "Like half-rate, but held frames show a blend of the last two Squish results instead of a repeat. Smoother at the same saving, with a hair of extra delay. Ticking it unticks plain half-rate.";
            d["Toggle_sq_AsyncSim"] = "Squish's physics runs on another CPU thread, so the main frame loses almost all its cost. Price: it shows one frame late. Can go together with half-rate. Switched off by itself while Show / hide colliders is on.";

            d["Sec_Performance and native bones/Native bone physics"] = "Many avatars carry their own spring or dynamic bones (hair, breasts, tails). Where they move the same flesh you painted, they fight these effects.";
            d["Toggle_NativeOff"] = "Switches off the avatar's own spring-bone, dynamic-bone and cloth solvers so they stop fighting the soft-body effects. Off: they run again. Press Save to keep it. Works together with: only bones driving painted regions, which narrows it down.";
            d["Toggle_NativeScoped"] = "Only matters while Disable spring/dynamic bones is ticked. On: only solvers whose bones carry the flesh you painted are switched off, so hair and tail keep their own physics. Off: all of them go. Works together with: the paint in Weight painting, which decides the list.";
            d["Button_SharpOverlay"] = "Press to colour the body by how jagged it is, live while it moves: blue = smooth curves, red = sharp points and edges. For finding spiky or crumpled spots. Press again to go back to the normal look. Costs some fps while on.";
            d["Button_HideMeshes"] = "Opens a list of the avatar's meshes. A lit mesh is left alone by the clothes follow: no follow, no skin guard, no fps cost. Nothing is hidden on screen, use Pose Studio's Hide Mesh for that. Works together with: Choose per garment... (Clothes, Garments), where Off does the same for one garment.";

            // ---- presets ----
            d["Sec_Presets"] = "Save the whole setup (every stage, clothes, paint, colliders, all meshes) under a name and bring it back later, or let a preset load by itself when a certain model appears.";
            d["Dropdown_Preset"] = "Your saved setups. Picking one only selects it: press Load preset to use it, Save preset to overwrite it, Delete preset to remove it. Kept in softfleshfield.presets.json.";
            d["Input_presetname"] = "Name for the setup you are about to save. Empty: Save preset overwrites the one picked in the list above.";
            d["Button_PresetSave"] = "Saves everything as it is now (settings, paint, colliders, clothes, all meshes) under the typed name. A name that exists is overwritten without asking. Written to disk at once.";
            d["Button_PresetLoad"] = "Replaces your whole current setup with the picked preset, paint included. Changes you did not save are lost and Undo cannot bring them back. Short pause while it re-fits. Also written to softfleshfield.json.";
            d["Button_PresetBind"] = "Remembers that the picked preset belongs to the model on screen: whenever this model loads, the preset loads with it. The model is recognised by its file name, ignoring version numbers and dates.";
            d["Button_PresetDelete"] = "Deletes the picked preset and its auto-load rules for good, no question asked. Manage presets... asks twice instead.";
            d["Input_autoname"] = "A piece of a model's name, at least 4 letters. Used by Auto-load when name includes. Numbers and versions like v2 are ignored, so 'luna' matches 'Luna v2.5'.";
            d["Button_PresetBindName"] = "Makes a rule: any model whose file name includes the typed text loads the picked preset. Needs a preset picked and at least 4 letters typed. Useful when the file name changes between versions.";
            d["Button_ManagePresets"] = "Opens a window listing your presets. Edit a name and press Enter to rename it (rules follow the new name), press Load, or Delete, which asks twice.";
            d["Button_ManageRules"] = "Opens a window listing your auto-load rules. Tick or untick one, edit its text, click its preset name to cycle to the next preset, or Delete (asks twice). It also shows how the current model is named.";
            d["Toggle_presetauto"] = "On: when a model loads, the first rule that matches it loads its preset before anything attaches, replacing the current setup. A model with no matching rule keeps what is live. Off: presets only load when you press Load. Saved at once.";
        }
    }
}
