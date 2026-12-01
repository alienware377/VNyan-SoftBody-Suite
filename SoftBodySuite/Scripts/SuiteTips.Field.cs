using System.Collections.Generic;

namespace SoftBodySuite
{
    public static partial class SuiteTips
    {
        // Field window: the section headings and the rows the plugin declares itself.
        // The per-effect rows carry their own texts in Field\*.cs.
        const string FieldMaster = "Field \u00b7 Master";

        // A sub-section is filed under the master heading. The hyphen headings are also
        // filed under their short names, in case the lookup splits the title at the hyphen.
        static void FieldSub(Dictionary<string, string> d, string label, string text)
        {
            d["Sec_" + FieldMaster + "/" + label] = text;
            d["Sec_" + label] = text;
            int at = label.IndexOf(" - ");
            if (at > 0)
            {
                string shortName = label.Substring(at + 3);
                d["Sec_" + label.Substring(0, at) + "/" + shortName] = text;
                d["Sec_" + FieldMaster + "/" + shortName] = text;
            }
        }

        static void AddField(Dictionary<string, string> d)
        {
            d["Sec_" + FieldMaster] = "The Field stage: a newer way to dent, ripple and jiggle flesh, worked out on a hidden copy of your painted regions. It runs after Wobble, Jell-o and Squish. The light on this line starts the whole stage (it is off at first), then raise Field Mix for each region. Everything below belongs to it and folds away with this line.";

            FieldSub(d, "Field \u00b7 Cage",
                "The hidden mesh the Field effect is worked out on, built from your painted regions. These settings decide how fine and how smooth it is. Cage Edge, Remesh Passes and Keep Pieces Apart only take effect when the cage is rebuilt: switch the Field box off and on.");
            FieldSub(d, "Field \u00b7 Contact",
                "How flesh gives way and bulges when a collider presses it. This is the base of the Squish looks. Needs colliders touching the painted region (see Colliders) and Intensity above 0. The Ripple and Fat Jiggle looks use only the plain dent from Dent Depth.");
            FieldSub(d, "Field \u00b7 Inflate",
                "Internal pressure: when part of the flesh is pressed in, the rest of the region swells. Part of the Squish and Inflate look. Switch Inflate on, and something has to press the flesh.");
            FieldSub(d, "Field - Organic",
                "Cartoon squash and stretch that follows how the body moves, even with nothing touching it. While it is on, its Collision settings replace several Field \u00b7 Contact sliders. Switch Organic Squash on to use it.");
            FieldSub(d, "Field \u00b7 Penetration",
                "A channel that opens around an object pushed into the flesh, grips it and drags along with movement. Switch Penetration on, and work with a fine cage (Cage Edge, 6 mm or less).");
            FieldSub(d, "Field - Impulse",
                "The shake energy shared by Ripple, Fat Jiggle and the jiggle of Organic and Penetration. It fills when a collider hits the flesh or the body jolts, then fades. These sliders only matter while one of those effects is running.");
            FieldSub(d, "Field - Ripple",
                "Waves that spread across the skin from a hit or a jolt. Switch Ripple on, then choose where waves start. Dent Depth also lives here but changes the dent of every effect.");
            FieldSub(d, "Field - Fat Jiggle",
                "A soft-fat tremor after a hit or jolt that settles back to rest. Switch Fat Jiggle on. It needs shake energy from a touch or a jolt (see Field - Impulse).");
            FieldSub(d, "Field - Push-out Ring",
                "Pressed-in flesh comes back up as a soft ring around the dent. Switch Push-out Ring on. It needs a dent from the Contact settings.");
            FieldSub(d, "Field - Lift",
                "A push by a hand or arm on part of the flesh also carries the rest of the flesh along, like lifting a breast from underneath. Switch Lift on.");
            FieldSub(d, "Field \u00b7 Presets",
                "Ready-made looks. One click sets every Field slider of the selected region to the look and picks its effect type. Your values for that region are replaced, but Field Mix is left alone. Select a region first.");

            d["Slider_fld_remeshsize"] =
                "How fine the hidden Field mesh is: the length of its triangle edges, in metres. 0.008 = 8 mm, which every preset was tuned at. Smaller: finer detail, but much slower. Larger: faster but blocky. Penetration wants 6 mm or finer. The cage is rebuilt a second after you let go, and Field stands still for a few seconds meanwhile.";
            d["Slider_fld_remeshpasses"] =
                "How many tidy-up rounds the hidden Field mesh gets while it is built. Higher: more even triangles and a slightly longer build. It only changes the build, not fps. The cage is rebuilt a second after you let go, and Field stands still for a few seconds meanwhile.";
            d["Slider_fld_projavg"] =
                "Softens the Field result when it is copied from the hidden mesh onto the avatar. Higher: broader, smoother movement with less sharp detail. 0 = off. Only whole numbers count, so 0.4 acts as 0. Costs a little fps at high values. Applies at once.";
            d["Slider_fld_proxysmooth"] =
                "Removes sharp peaks and spikes from the Field result without shrinking the overall shape. Higher: fewer spikes, slightly softer detail. 0 = off. Only whole numbers count. Try this first if you see spikes; Projection Average blurs more. Applies at once.";
            d["Toggle_fld_cagepieces"] =
                "On: painted pieces that only meet through unpainted skin, like two breasts with a closed cleavage, each get their own part of the cage, so one never drags the other along. Off: they share one cage and can pull on each other. Changing it rebuilds the cage, which takes a short pause.";
            d["Toggle_fld_HalfRate"] =
                "On: Field is worked out every second frame and the last result is reused in between. Much cheaper, a little less smooth. Off: worked out every frame. It cannot be on together with Half Rate (blend), and Async Sim replaces it while that is on.";
            d["Toggle_fld_HalfRateLerp"] =
                "On: like Half Rate, but what you see is the middle of the last two results, so movement is smoother at the cost of a little extra delay. Off: no blending. Switching it on turns Half Rate off. Async Sim replaces it while that is on.";
            d["Toggle_fld_AsyncSim"] =
                "On: the Field maths runs on a background thread while the frame draws. Higher fps, and the effect shows one frame later. Off: it runs inside the frame. It replaces Half Rate while on. If it ever fails it switches itself off for the session.";
        }
    }
}
