using System.Collections.Generic;

namespace SoftBodySuite
{
    public static partial class SuiteTips
    {
        static void AddJelloSquish(Dictionary<string, string> d)
        {
            AddJello(d);
            AddSquish(d);
        }

        static void AddJello(Dictionary<string, string> d)
        {
            // ---- headings ----
            d["Sec_Jell-o"] = "The jelly stage: the soft area lags behind the body and wobbles like set jelly. It runs after Wobble and before Squish. "
                + "The tick box turns the whole stage on or off and keeps your values. Sim cage and Edge seam are shared by every region; "
                + "Motion and Advanced solver belong to the region picked in Mesh & Region. Jiggle strength and Jiggle settle time (Overall jiggle) scale this stage too.";
            d["Sec_Jell-o/Sim cage"] = "The evenly spaced physics mesh the jelly runs on, built from your painted areas. Your visible body is not changed, only the physics sees it. "
                + "Without it each region runs on the model's own uneven triangles. Cage edge length, Remesh passes, Softness and Peak smoothing only work while Simulate on a remeshed cage is on.";
            d["Sec_Jell-o/Edge seam (painted / unpainted)"] = "Evens out the border where painted skin meets unpainted skin, so the jelly does not leave a crease or a step there. "
                + "Works with or without the sim cage. The same three sliders also smooth the border of clothes that are moved onto the body (Clothes).";
            d["Sec_Jell-o/Motion"] = "How the soft area moves, for the region picked in Mesh & Region. Each region keeps its own numbers, even on a shared cage. "
                + "Colliders added for the region (Colliders) also push the jelly.";
            d["Sec_Jell-o/Advanced solver (rarely needed)"] = "Fine controls of the jelly maths. The defaults suit most avatars; change these only to fix a specific problem, "
                + "such as too soft or too slow.";

            // ---- Sim cage ----
            d["Toggle_useremesh"] = "On: the jelly runs on an evenly spaced physics mesh built from your painted areas, so it is smoother with fewer spikes. "
                + "Off: it runs on the model's own triangles. Switching it rebuilds everything with a pause of a few seconds where the jelly stands still. "
                + "Needed for the other Sim cage sliders and, unless Bind clothes to the WHOLE body surface is on, for Move the clothes onto the body (Clothes).";
            d["Toggle_cagepieces"] = "On: painted pieces that only touch through unpainted skin, like two breasts pressed together, get their own parts of the sim cage, "
                + "so one never drags the other along. Off: they can share cage points where they meet. Changing it rebuilds with a short pause. "
                + "Does nothing without Simulate on a remeshed cage.";
            d["Slider_remeshsize"] = "How coarse the physics mesh is, as the distance between its points. 0.008 = 8 mm, 0.025 = 2.5 cm. "
                + "Smaller: finer ripples but slower, and a longer pause when it builds. Larger: faster but blobbier. Capped at about 12000 points, so tiny values on big areas are raised. The cage is rebuilt shortly after you let go, with a pause of a few seconds where the jelly stands still.";
            d["Slider_remeshpasses"] = "How many tidy-up rounds the cage build runs to space its points evenly (5 to 20). "
                + "Higher: a more even cage but a longer pause when it builds. It costs nothing while running. The cage is rebuilt shortly after you let go. Only matters with Simulate on a remeshed cage.";
            d["Slider_projavg"] = "Blurs the jiggle over neighbouring cage points before it reaches the body, so bumps get wider and softer. "
                + "Higher: smoother and rounder, less detail. 0 = off. Each step costs a little fps. On a finer cage the same number spreads over a shorter distance. "
                + "Only with Simulate on a remeshed cage. Works together with: Peak smoothing, which only trims sharp spikes; try that first.";
            d["Slider_proxysmooth"] = "Flattens sharp spikes and needles in the jiggle while the overall size of the motion stays. "
                + "Higher: smoother skin, fewer spikes. 0 = off. Each step costs a little fps. "
                + "Only with Simulate on a remeshed cage.";

            // ---- Edge seam ----
            d["Slider_seamlevel"] = "How strongly the jiggle is smoothed in the strip along the painted edge. "
                + "Higher: a softer, flatter blend into the still skin, with less jiggle near the border. 0 = none. "
                + "Does nothing while Seam smoothing range is 0. A high level over a wide range costs some fps.";
            d["Slider_seamrange"] = "How wide the strip along the painted edge is, measured from the edge to each side. 0.028 = 2.8 cm. "
                + "0 = seam smoothing is off completely, and Seam smoothing level and Seam max stretch then do nothing. "
                + "Wider: a longer, gentler blend; too wide smooths away the jiggle of the whole area.";
            d["Slider_seammax"] = "Limits how far skin may move compared with how far it is from the painted edge: at most this much movement for every Seam smoothing range of distance. "
                + "0.0028 = 2.8 mm. Lower: a flatter, more gradual ramp, but too low flattens the whole area's jiggle. 0 = no limit. "
                + "Does nothing while Seam smoothing range is 0.";
            d["Button_ShowRemesh"] = "Shows or hides the hidden physics meshes over the avatar: the Jell-o cage in blue to red (more paint = redder) and the Field cage in green to yellow. They ride the moving body, so you can see how fine they are and where they stop. The line at the top of this window says how many points each has, or why there is none. Costs some fps while shown.";

            // ---- Motion ----
            d["Slider_jel_damping"] = "How quickly the swinging dies down. Higher: stops sooner, less bounce. Lower: keeps swinging longer. "
                + "0 = nothing slows it, so only the limits below hold it back. 1 = no swing, it just follows the body. "
                + "Applied every physics step, so more Jell-o substeps (Performance and native bones) stop it sooner. "
                + "Works together with: Jiggle settle time (Overall jiggle), which shortens the swing for every stage.";
            d["Slider_jel_gravity"] = "How much the soft area sags downward. Higher: hangs lower. 0 = no sag. "
                + "Gentle: it only hangs visibly when Stay near skeleton spot is low. "
                + "Always on: it is not tied to Gravity only when the parent bone leaves rest (Weight painting).";
            d["Slider_jel_xattach"] = "How firmly the soft area is pulled back to where the skeleton (and Wobble) puts it. "
                + "Higher: tighter, wobbles less far. Lower: looser, drifts more. "
                + "0 = no pull inside the painted area; the painted edge always stays glued to the skin. "
                + "Works together with: Max stretch (m), the hard limit on how far it may drift.";
            d["Slider_jel_xmaxstretch"] = "The furthest a point can drift from where the skeleton puts it, at full paint. 0.01 = 1 cm, 0.1 = 10 cm. "
                + "Lightly painted spots are held tighter. Lower: tight, small jiggle that stops dead against the limit if too low. Higher: big loose swings that can look stretched. "
                + "Below 0.005 counts as 0.005 (5 mm). Separate from Max deform (Wobble).";
            d["Slider_jel_xtether"] = "Stops the middle of a big painted area from stretching far away from the edge that holds it. "
                + "0.25 = a point may get at most 25% farther from the nearest holding edge than it is at rest. Lower: held tighter, 0 = no extra reach at all. 1 = off. "
                + "Needs unpainted or lightly painted skin at the border to hold on to. Works together with: Max stretch (m).";
            d["Slider_jel_xcolrelax"] = "How completely the jelly is pushed out of a mesh collider (a whole mesh used as a collider) on each step. "
                + "Higher: skin is cleared at once, can look hard. Lower: softer, skin may sink in and ease out slowly. Below 0.05 counts as 0.05. "
                + "Sphere and capsule colliders always push out fully, so this does nothing for them or with no colliders (Colliders).";

            // ---- Advanced solver ----
            d["Slider_jel_xiter"] = "How many times per physics step the jelly re-checks its shape, its edge glue and collisions. "
                + "Higher: firmer and cleaner contact, but it costs more fps. 1 = fastest and still works. Whole numbers, 1 to 20. "
                + "On a shared cage the first painted region's value is used for every region. Works together with: Jell-o substeps (Performance and native bones), which multiply the cost.";
            d["Slider_jel_xpressure"] = "When part of the soft area is pushed in, usually by a collider (Colliders), the rest swells out to make up for it, like a squeezed water balloon. "
                + "Higher: more swelling. 0 = off. The swelling never goes past 2 cm. "
                + "Costs a little fps while something is pressing.";
        }

        static void AddSquish(Dictionary<string, string> d)
        {
            // ---- headings ----
            d["Sec_Squish"] = "The dent stage: where a collider (a hand, an arm, a whole mesh) presses on the soft area, the skin gives way and the flesh is pushed aside. "
                + "It runs after Jell-o, so the dent rides on the jiggling body. The tick box turns the stage on or off and keeps your values. "
                + "Needs painted regions and colliders (Colliders). Jiggle strength (Overall jiggle) scales the dent too.";
            d["Sec_Squish/Contact squish"] = "How the soft area gives way under a collider from the Colliders section. "
                + "Nothing happens until a collider touches it, apart from Region self-squish, which needs two or more painted regions on the same mesh. "
                + "If Field Mix (Field \u00b7 Master) is above 0, the Field stage adds its own dent on top.";
            d["Sec_Squish/Penetration limit"] = "A safety limit for deep presses by a whole-mesh collider. Once the dent gets deeper than Max dent, "
                + "the extra push moves bones or the whole area away instead of letting the collider sink in. "
                + "The three Evacuate sliders only do something when a press goes past Max dent.";

            // ---- Contact squish ----
            d["Slider_sq_squish"] = "How deep and soft the dent is where a collider presses on the skin. Higher: deeper, squashier. "
                + "0 = no soft dent, though the skin is still kept out of the collider. Needs colliders (Colliders). "
                + "Works together with: Field Mix (Field \u00b7 Master). Above 0, the Field stage dents the same press again on top of this one.";
            d["Slider_sq_squishdepth"] = "Sets how deep the soft dent can go. 0.03 = 3 cm. "
                + "0 = automatic, about 40% of the region's size, kept between 2 and 8 cm. "
                + "Higher: deeper dents, and a stronger push from Bulge level. Lower: shallow dents. Squish level scales within this depth.";
            d["Slider_sq_bulge"] = "When something presses in, how much flesh is pushed out sideways around it, and how far the whole painted area slides away from the press. "
                + "Higher: more swelling around the press and more slide. Lower: only the dent itself. 0 = none. "
                + "Too high: the area slides about and balloons. Needs colliders (Colliders).";
            d["Slider_sq_selfsquish"] = "Painted regions on the same mesh push each other apart when they overlap, like two breasts pressed together. No collider needed. "
                + "Higher: they flatten against each other more. 0 = off. Does nothing with one region. "
                + "Judged by each region's rough overall size, not exact skin contact. Each region's own value sets how much it gets pushed.";

            // ---- Penetration limit ----
            d["Slider_sq_maxdent"] = "The deepest a whole-mesh collider (Colliders) may sink into the skin. 0.05 = 5 cm. "
                + "Past it the skin stops denting and the extra push goes to the Evacuate sliders. "
                + "Lower: gives way sooner. Higher: lets the collider sink further. 0 (or under 5 mm) counts as 7 cm; it does not switch the limit off. "
                + "Does nothing for sphere or capsule colliders.";
            d["Slider_sq_evacbone"] = "When a mesh collider presses past Max dent, slides the region's own bones (like breast bones) away from the press. "
                + "Higher: bigger shift, up to 20 cm. 0 = bones stay. "
                + "Only bones that mostly belong to the painted area move, and only the top bone of each chain; clothes weighted to them go along. "
                + "Spring bones on them can fight this (Disable spring/dynamic bones, Performance and native bones).";
            d["Slider_sq_evacall"] = "Also moves the nested child bones one by one, on top of their parent's shift. "
                + "It multiplies Evacuate: move bones, so it does nothing while that is 0. "
                + "0 = only the top bone of each chain moves, the safe choice. Higher: a finer, deeper local give-way; raise it slowly on messy rigs.";
            d["Slider_sq_evacblob"] = "When a mesh collider presses past Max dent, slides the whole painted area away from the press and flattens it a little, like a water balloon. "
                + "Works with no bones at all. Higher: bigger slide, up to 25 cm. 0 = off. "
                + "Works together with: Evacuate: move bones. If both are raised the area moves twice, so lower one.";
        }
    }
}
