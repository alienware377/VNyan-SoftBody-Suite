# Soft Dent

Soft Dent presses your avatar's own fingers, thumbs and palms into the body. Skin sinks in
under each finger, with a soft wall around it and an optional ring of flesh pushed up around
the dent. It runs in the shader on the GPU, so it is cheap and follows every frame of your
tracking.

It works on **Poiyomi** materials and needs
[Material Studio](https://github.com/alienware377/VNyan-Material-Studio) (v1.2.0 or newer)
once, to build the dent into the locked shaders of the materials you choose.

## Setting it up

1. Install the suite (it installs Soft Dent next to Soft Body Suite) and start VNyan.
2. Open **Material Studio**, pick the skin material (and any clothes that sit over the parts
   you will touch, so they dent with the skin), and tick **Soft dent**.
   Material Studio locks those materials again in the background, with the dent built in.
   This takes a minute or two and is saved with the model, like any other Material Studio edit.
   Locking runs Unity in the background, so it needs what Material Studio's locking needs:
   Unity 2019.4.31f1, your VSF SDK project and, for materials that came already locked, your
   Poiyomi package.
3. Open **Soft Dent** from the plugins menu and check that **On** is ticked.
   The top of the window says how many materials have the dent and how deep the hands press.

Leave **Soft dent** off for hair, jewellery and other thin parts.

Without Soft Dent running, a material with the dent looks and renders exactly as before.
A `.vsfavatar` exported from Material Studio keeps the dent in its shaders.

## With Soft Body Suite

The suite's colliders push flesh away from a hand before the hand can touch it, so on their
own they would leave nothing for Soft Dent to press. With **Let hands through the soft body**
on (the default), Soft Dent asks the suite to leave the hands out of its colliders while it
runs (forearms still push). Everything else in the suite (jiggle, wobble, clothes, other
colliders) keeps working. Turn it off to have the suite push the flesh away from the hands as
before. If Soft Dent is turned off or removed, the suite takes the hands back within two
seconds.

## Clap flesh wave

If the suite's **Wobble** stage has **Clap** and **Clap flesh wave** on, Soft Dent draws the
same wave again in the shader, at the same moment and in the same place, with its own lighting,
so the wave shows on toon shading too. **Clap wave in the shader** sets how deep (1 = as deep as
the suite's own wave, on top of it; 0 = off). It needs the dent from Material Studio v1.2.0 or
newer: if Soft Dent says some materials are from an older Material Studio, select them in
Material Studio and click **Lock again** next to **Soft dent**.

Material Studio v1.2.2 builds a faster dent: the shader skips the dent maths for every point
that no hand is near. Materials locked with an older version keep working; Soft Dent's window
counts them as "older, slower dent", and **Lock again** in Material Studio v1.2.2 or newer
upgrades them.

## Settings

| Section | Setting | What it does |
|---|---|---|
| Dent shape | Soft edge | How far around a finger the skin is pulled in with it |
| | Deepest press | The deepest dent a hand can make; anything further in counts as the other side of the body |
| | Bulge, Bulge width | The raised ring of flesh around a dent (0 = none) |
| | Shading detail | How finely the lighting of a dent is worked out |
| Hands | Hands and fingers dent | Fingers, thumbs and palms of both hands |
| | Finger thickness | Scales the finger and palm sizes measured from your hands |
| | Finger size, Palm size | Fixed sizes instead of the measured ones (0 = measured) |
| | Hands never dent themselves | The skin of the hands and forearms never dents |
| Soft Body Suite | Let hands through the soft body | See above |
| | Clap wave in the shader | The suite's clap flesh wave drawn again by the shader (0 = off) |
| Test ball | Test ball | A ball that presses into the chest and back out, to check the dent without moving |
| Performance | Check press every N frames | How often the press depth is measured (it drives the bulge ring) |

## Limits

- Hands only: the fingers, thumbs and palms of a humanoid rig with finger bones.
- Up to 40 finger and palm shapes in total (both hands use 36).
- Poiyomi only, and only locked Poiyomi (ticking **Soft dent** locks the material).
- A finger thinner than the gaps between the mesh's points cannot press a crisp groove; the
  dent then reads as a soft hand print. **Soft edge** smooths it.
- Fingers only dent what they actually reach. If an arm cannot reach a spot in the avatar's
  pose, nothing dents there.
