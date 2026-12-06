# Menhir shaders (`.mshader`)

A small GLSL-like language for the **surface** of an object: what color it is, how shiny, how transparent, what it
glows with. Lighting, shadows and the sky stay the engine's job; a shader only changes the surface the lighting
works on.

New projects start with three shaders in `Assets/Shaders`: `Standard` (tint + emission), `Transparent` (**Opacity**,
tint) and `Glow` (a pulsing rim light, showing the inputs). Pick one in a Mesh Renderer's **Shader** field; its
params show up under the other properties.

```
shader "Menhir/Transparent"          // optional, defaults to the file name
mode transparent                     // opaque (default) | cutout [threshold] | transparent

param float Opacity = 0.5 range 0 1  // float | vec2 | vec3 | vec4 | color | bool
param color Tint = 1 1 1 1           // linear; a color may give just r g b

functions {                          // optional helper functions, plain GLSL
    float Pulse(float t) { return 0.6 + 0.4 * sin(t); }
}

surface {                            // plain GLSL, the body of the surface function
    albedo = albedo * Tint.rgb;
    alpha  = alpha * Tint.a * Opacity;
}
```

## In the `surface` block

| Name | Type | |
|------|------|-|
| `albedo` | `vec3` | base color, starts as the Mesh Renderer's Color |
| `alpha` | `float` | opacity, starts as the Color's alpha (used by `transparent` and `cutout`) |
| `metallic`, `smoothness` | `float` | start as the Mesh Renderer's values |
| `emission` | `vec3` | light the surface gives off, starts at 0 |
| `worldPos`, `normal`, `viewDir` | `vec3` | read-only: position, surface normal, direction to the camera (world space) |
| `time` | `float` | read-only: seconds since the game started |
| each `param` | its type | read-only, by its name (`bool` params are `bool`) |

All of GLSL 3.30 works (`mix`, `pow`, `dot`, `if`, loops…); `return;` ends the surface early.

## Global shaders (`screen` block)

A shader with a `screen { }` block (instead of, or next to, `surface`) works on the **whole image**. Add a
**Global Shader** component (Rendering) to an entity of the scene and pick the shader; the first one in the scene
is used. The block runs last, after tonemapping, on the displayed picture:

```
shader "Menhir/Screen Grade"
param float Saturation = 1 range 0 2
param color Tint = 1 1 1 1
screen {
    float gray = dot(color, vec3(0.299, 0.587, 0.114));
    color = mix(vec3(gray), color, Saturation);
    color *= Tint.rgb;
}
```

| Name | Type | |
|------|------|-|
| `color` | `vec3` | the displayed color (0-1, gamma encoded): read it, change it |
| `uv` | `vec2` | position on the screen, 0-1 |
| `resolution` | `vec2` | size of the image in pixels |
| `time` | `float` | seconds since the start |
| `depth` | `float` | the **depth buffer**: distance from the camera to what is drawn there, in world units (the camera's far plane for the sky) |
| each `param` | its type | as in `surface` |

`ScreenGrade` (saturation, contrast, tint) and `DepthFog` (fog by distance, uses `depth`) are in new projects. It is compiled into the post-processing's last
pass, at build time like the others (`SHDR` chunk); a global shader without a screen block is ignored with a warning.

## Modes

- `opaque`: alpha is ignored.
- `cutout [threshold]`: pixels with alpha below the threshold (0.5 by default) are dropped.
- `transparent`: alpha blended. Drawn after the opaque objects, far to near, without writing depth, and they cast no shadows.

## Params

At most 16 per shader. `param <type> <Name> [= values] [range min max]`: `range` is for floats and gives the
inspector a slider. A Mesh Renderer stores only the values that differ from the defaults (`ShaderParams`).

## Compiling

- **File → Build** parses every shader the built scenes use and compiles them into the game's mesh fragment
  shader (one `Surface_N` function per shader, one program, so lighting and shadows work as for any object); the
  result is the `SHDR` chunk of `GameData.binchunk` ([BinChunk.md](BinChunk.md)). A shader with an error (a
  missing block, an unknown param type, a duplicated name…) fails the build with its file and line.
- The editor does the same with the shaders of the open scenes. A shader that does not parse is logged once and its
  objects use the default surface; the same if the graphics driver rejects the GLSL (its message is logged).
- Errors inside the GLSL itself are reported by the graphics driver, in the editor's log, or when the game starts.
