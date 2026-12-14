// 3D playback of a recording and its depth video. Kept identical to the web player's WebGL shaders (Web~/src/shaders.ts),
// which describe each pass: change both together. Texture coordinates here are the web player's, from the picture's top-left:
// the passes into intermediate textures store them that way, the depth plane's rows are top-down already, and the picture
// (_MainTex, bottom-left origin) is read flipped. Colors are compared and stored in display space, as the web player's.
//
// Once per video frame: Refine (depth rebuilt at the picture's resolution), Cells (each cell's depth range and whether it
// holds an edge), CellColors and Downsample (a blur pyramid) and Back (what is behind each cell). Each displayed frame: BackMesh (what is behind, reaching
// beyond the frame, drawn twice: what is hidden, then the pixels that are themselves behind) and FrontMesh (the picture).
Shader "Hidden/NativeRuntimeRecorder/DepthView" {
    Properties { _MainTex("Color", 2D) = "black" {} }
    SubShader {
        Cull Off
        HLSLINCLUDE
        #pragma target 3.5
        #include "UnityCG.cginc"
        sampler2D _MainTex, _Depth, _Refined, _Cells, _CellColors, _Back, _Source, _Blur2, _Blur3;
        float2 _DepthTexel, _Grid, _CellSize, _Texel;
        float _FilterRadius, _ColorWeight, _None, _Threshold, _Reach, _EdgeBlur, _Aspect, _Layer, _Bias;

        float4 Sample(sampler2D map, float2 uv) { return tex2Dlod(map, float4(uv, 0, 0)); }
        // The picture as drawn (linear in a linear project), and in display space as compared and stored.
        float3 Picture(float2 uv) { return Sample(_MainTex, float2(uv.x, 1 - uv.y)).rgb; }
        float3 Color(float2 uv) {
            float3 rgb = Picture(uv);
            #ifndef UNITY_COLORSPACE_GAMMA
            rgb = LinearToGammaSpace(rgb);
            #endif
            return rgb;
        }
        float3 FromDisplay(float3 rgb) {
            #ifndef UNITY_COLORSPACE_GAMMA
            rgb = GammaToLinearSpace(rgb);
            #endif
            return rgb;
        }
        // A refined sample's depth: 0 far, 1 near.
        float DepthOf(float4 refined) { return refined.r + refined.b / 255; }
        // Mirrors coordinates beyond 0-1 back into the frame.
        float2 Mirror(float2 uv) { float2 t = uv + 1; return abs(t - 2 * floor(t * .5) - 1); }
        // The (x, y)th of six by six samples across a cell (start, size): pixel centers from the pixel before the cell to the one
        // after it.
        float2 CellTap(float2 start, float2 size, int x, int y) {
            float2 first = floor(start / _Texel + .5) - 1, last = floor((start + size) / _Texel + .5);
            float2 index = clamp(floor(first + (last - first) * float2(x, y) * .2 + .5), 0, 1 / _Texel - 1);
            return (index + .5) * _Texel;
        }

        // The camera (see DepthViewSettings.Camera): each point at its distance along its own ray, seen from the turned camera.
        float4 _Turn;   // cos yaw, sin yaw, cos pitch, sin pitch
        float4 _Camera; // aspect, focal length, depth scale, focus
        float _Range;   // distances drawn, for the depth buffer
        float4x4 _Projection; // OpenGL's clip space to this platform's, into a texture
        float4 Project(float2 uv, float depth, float bias) {
            float f = _Camera.y, z = max(f + (_Camera.w - depth) * _Camera.z, .1 * f);
            float3 p = float3(float2((uv.x - .5) * _Camera.x, .5 - uv.y) * (z / f), z - f);
            p.xz = float2(p.x * _Turn.x + p.z * _Turn.y, p.z * _Turn.x - p.x * _Turn.y);
            p.yz = float2(p.y * _Turn.z + p.z * _Turn.w, p.z * _Turn.z - p.y * _Turn.w);
            float away = max(p.z + f, .05 * f);
            float2 screen = p.xy * (f / away);
            return mul(_Projection, float4(screen.x * 2 / _Camera.x, screen.y * 2, saturate(away / _Range + bias) * 2 - 1, 1));
        }
        // The corner (0 or 1 on each axis) of the kth of a quad's six corners: two triangles, (0,0) (1,0) (0,1) and (0,1) (1,0) (1,1).
        float2 QuadCorner(uint k) { return float2(k == 1 || k == 4 || k == 5 ? 1 : 0, k == 2 || k == 3 || k == 5 ? 1 : 0); }
        ENDHLSL

        Pass {
            Name "Refine"
            ZTest Always ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float2 TapAt(float2 uv, int x, int y) { return uv + float2(x, y) * _DepthTexel * _FilterRadius; }
            // A depth sample: 0 far to 1 near (luma 32 to 235), or _None where none was recorded (luma 16).
            float DepthAt(float2 tap) {
                float luma = Sample(_Depth, tap).r * 255;
                return luma < 24 ? _None : saturate((luma - 32) / 203);
            }
            float4 frag(v2f_img input) : SV_Target {
                float2 uv = input.uv;
                float3 center = Color(uv);
                float depths[9];
                float low = 1, high = 0;
                [unroll] for (int y = 0; y < 3; ++y)
                [unroll] for (int x = 0; x < 3; ++x) {
                    float depth = DepthAt(TapAt(uv, x - 1, y - 1));
                    depths[y * 3 + x] = depth;
                    low = min(low, depth); high = max(high, depth);
                }
                float jump = 0;
                [unroll] for (int k = 0; k < 3; ++k)
                [unroll] for (int l = 0; l < 2; ++l) {
                    jump = max(jump, abs(depths[k * 3 + l] - depths[k * 3 + l + 1]));
                    jump = max(jump, abs(depths[l * 3 + k] - depths[l * 3 + k + 3]));
                }
                float split = (low + high) * .5;
                bool edge = jump > _Threshold;
                float4 nearColor = 0, farColor = 0;
                float3 nearDepth = 0, farDepth = 0;
                [unroll] for (int j = 0; j < 3; ++j)
                [unroll] for (int i = 0; i < 3; ++i) {
                    float2 tap = TapAt(uv, i - 1, j - 1);
                    float depth = depths[j * 3 + i];
                    float3 color = Color(tap), difference = color - center;
                    float spatial = (i == 1 ? 1 : .6) * (j == 1 ? 1 : .6), w = spatial * exp(-dot(difference, difference) * _ColorWeight);
                    if (!edge || depth >= split) { nearColor += float4(color * spatial, spatial); nearDepth += float3(w * depth, w, spatial * depth); }
                    else { farColor += float4(color * spatial, spatial); farDepth += float3(w * depth, w, spatial * depth); }
                }
                bool near = true, contrast = false;
                if (edge) {
                    float3 nearMean = nearColor.rgb / nearColor.a, farMean = farColor.rgb / farColor.a, across = nearMean - farMean;
                    float3 toNear = center - nearMean, toFar = center - farMean;
                    contrast = dot(across, across) > .01;
                    near = contrast ? dot(toFar, across) >= .1 * dot(across, across) : dot(toNear, toNear) <= 4 * dot(toFar, toFar);
                }
                float3 side = near ? nearDepth : farDepth;
                float depth = side.y > 1e-4 ? side.x / side.y : side.z / (near ? nearColor.a : farColor.a);
                if (contrast) depth = near ? high : low;
                float high8 = floor(depth * 255) / 255;
                return float4(high8, 0, (depth - high8) * 255, 1);
            }
            ENDHLSL
        }

        Pass {
            Name "Cells"
            ZTest Always ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img input) : SV_Target {
                float2 start = floor(input.uv * _Grid) * _CellSize, size = min(start + _CellSize, 1) - start;
                float depths[36];
                float low = 1, high = 0;
                [unroll] for (int y = 0; y < 6; ++y)
                [unroll] for (int x = 0; x < 6; ++x) {
                    float depth = DepthOf(Sample(_Refined, CellTap(start, size, x, y)));
                    depths[y * 6 + x] = depth;
                    low = min(low, depth); high = max(high, depth);
                }
                float jump = 0;
                [unroll] for (int j = 0; j < 6; ++j)
                [unroll] for (int i = 0; i < 5; ++i) {
                    jump = max(jump, abs(depths[j * 6 + i] - depths[j * 6 + i + 1]));
                    jump = max(jump, abs(depths[i * 6 + j] - depths[i * 6 + j + 6]));
                }
                float edge = jump > max(_Threshold, .5 * (high - low)) ? 1 : 0;
                return float4(low, high, edge, 1);
            }
            ENDHLSL
        }

        Pass {
            Name "CellColors"
            ZTest Always ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img input) : SV_Target {
                float2 start = floor(input.uv * _Grid) * _CellSize, size = min(start + _CellSize, 1) - start;
                return float4((Color(start + size * float2(.25, .25)) + Color(start + size * float2(.75, .25))
                    + Color(start + size * float2(.25, .75)) + Color(start + size * float2(.75, .75))) * .25, 1);
            }
            ENDHLSL
        }

        Pass {
            Name "Downsample"
            ZTest Always ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img input) : SV_Target {
                float2 d = _Texel * .25;
                return (Sample(_Source, input.uv + float2(-d.x, -d.y)) + Sample(_Source, input.uv + float2(d.x, -d.y))
                    + Sample(_Source, input.uv + float2(-d.x, d.y)) + Sample(_Source, input.uv + d)) * .25;
            }
            ENDHLSL
        }

        Pass {
            Name "Back"
            ZTest Always ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img input) : SV_Target {
                float2 index = floor(input.uv * _Grid);
                float4 cell = Sample(_Cells, (index + .5) / _Grid);
                float split = (cell.r + cell.g) * .5;
                // In a cell on an edge, behind its nearer surface is its farther one.
                float4 own = float4(Sample(_CellColors, (index + .5) / _Grid).rgb, split);
                if (cell.b > .5) {
                    float2 start = index * _CellSize, size = min(start + _CellSize, 1) - start;
                    float4 farther = 0;
                    float depthSum = 0;
                    [unroll] for (int y = 0; y < 6; ++y)
                    [unroll] for (int x = 0; x < 6; ++x) {
                        float2 tap = CellTap(start, size, x, y);
                        float depth = DepthOf(Sample(_Refined, tap));
                        if (depth < split) { farther += float4(Color(tap), 1); depthSum += depth; }
                    }
                    return float4(farther.rgb / farther.a, depthSum / farther.a);
                }
                // Rings from the next cell out, doubling, weighted steeply by distance: the nearest farther surface decides.
                float4 sum = 0;
                float sumDepth = 0;
                [loop] for (int ring = 0; ring < 6; ++ring) {
                    float radius = pow(2, ring);
                    if (radius > _Reach * 1.5) break;
                    radius = min(radius, _Reach);
                    float weight = 1 / (radius * radius * radius * radius);
                    [unroll] for (int k = 0; k < 8; ++k) {
                        float angle = (k + .5 * ring) * .785398;
                        float2 other = index + floor(float2(cos(angle), sin(angle)) * radius + .5);
                        if (other.x < 0 || other.y < 0 || other.x >= _Grid.x || other.y >= _Grid.y) continue;
                        float4 near = Sample(_Cells, (other + .5) / _Grid);
                        float depth = (near.r + near.g) * .5;
                        if (near.b < .5 && depth < own.a - _Threshold) {
                            sum += float4(Sample(_CellColors, (other + .5) / _Grid).rgb, 1) * weight;
                            sumDepth += depth * weight;
                        }
                    }
                }
                return sum.a > 0 ? float4(sum.rgb / sum.a, sumDepth / sum.a) : own;
            }
            ENDHLSL
        }

        Pass {
            Name "BackMesh"
            ZTest LEqual ZWrite On
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float2 _MeshCorners, _MeshSpacing; // corners across and down; their spacing in texture coordinates
            float _Margin;
            struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
            float BackDepth(float2 uv) { return Sample(_Back, Mirror(uv)).a; }
            Varyings vert(uint id : SV_VertexID) {
                uint quad = id / 6, columns = (uint)_MeshCorners.x - 1;
                float2 corner = float2(quad % columns, quad / columns) + QuadCorner(id % 6);
                float2 position = min(-_Margin + corner * _MeshSpacing, 1 + _Margin);
                Varyings output;
                output.uv = position;
                // Beyond the frame, the depth blurred as the color is (see Blurred).
                float depth = BackDepth(position);
                float2 outside = max(max(-position, position - 1), 0) * float2(_Aspect, 1);
                float2 r = length(outside) * _EdgeBlur * float2(1 / _Aspect, 1);
                if (r.y > 0)
                    depth = (depth + BackDepth(position + r * float2(.5, 0)) + BackDepth(position - r * float2(.5, 0))
                        + BackDepth(position + r * float2(0, .5)) + BackDepth(position - r * float2(0, .5))
                        + BackDepth(position + r * float2(.7071, .7071)) + BackDepth(position - r * float2(.7071, .7071))
                        + BackDepth(position + r * float2(.7071, -.7071)) + BackDepth(position - r * float2(.7071, -.7071))) / 9;
                output.position = Project(position, depth, _Bias);
                return output;
            }
            float3 _BlurScales; // texels of the blur pyramid's levels, in picture pixels
            float _Height;
            // A level of the blur pyramid: the picture, then the cells' colors averaged by one, four and sixteen cells.
            float3 LevelAt(int level, float2 uv) {
                uv = Mirror(uv);
                if (level == 0) return Picture(uv);
                if (level == 1) return Sample(_CellColors, uv).rgb;
                if (level == 2) return Sample(_Blur2, uv).rgb;
                return Sample(_Blur3, uv).rgb;
            }
            // Nine samples over a disc of radius r (texture coordinates) from a level of the pyramid, as drawn.
            float3 Ring(int level, float2 uv, float2 r) {
                float3 sum = LevelAt(level, uv) + LevelAt(level, uv + r * float2(.5, 0)) + LevelAt(level, uv - r * float2(.5, 0))
                    + LevelAt(level, uv + r * float2(0, .5)) + LevelAt(level, uv - r * float2(0, .5))
                    + LevelAt(level, uv + r * float2(.7071, .7071)) + LevelAt(level, uv - r * float2(.7071, .7071))
                    + LevelAt(level, uv + r * float2(.7071, -.7071)) + LevelAt(level, uv - r * float2(.7071, -.7071));
                return level == 0 ? sum / 9 : FromDisplay(sum / 9);
            }
            // The picture blurred over radius (frame heights): the ring read from the levels whose texels are about half its
            // spacing apart, blended between the two nearest, so a wide blur is smooth rather than nine copies.
            float3 Blurred(float2 uv, float radius) {
                float2 r = radius * float2(1 / _Aspect, 1);
                float texel = max(radius * _Height * .25, 1);
                if (texel < _BlurScales.x) return lerp(Ring(0, uv, r), Ring(1, uv, r), log(texel) / log(_BlurScales.x));
                if (texel < _BlurScales.y) return lerp(Ring(1, uv, r), Ring(2, uv, r), log(texel / _BlurScales.x) / log(_BlurScales.y / _BlurScales.x));
                if (texel < _BlurScales.z) return lerp(Ring(2, uv, r), Ring(3, uv, r), log(texel / _BlurScales.y) / log(_BlurScales.z / _BlurScales.y));
                return Ring(3, uv, r);
            }
            float4 frag(Varyings input) : SV_Target {
                float2 uv = input.uv;
                float2 outside = max(max(-uv, uv - 1), 0) * float2(_Aspect, 1);
                if (outside.x + outside.y > 0) {
                    if (_Layer > .5) discard;
                    float radius = length(outside) * _EdgeBlur;
                    return float4(radius > 1e-4 ? Blurred(uv, radius) : LevelAt(0, uv), 1);
                }
                float2 index = (min(floor(uv * _Grid), _Grid - 1) + .5) / _Grid;
                float4 cell = Sample(_Cells, index);
                float split = (cell.r + cell.g) * .5;
                bool own = cell.b > .5 ? DepthOf(Sample(_Refined, uv)) < split : Sample(_Back, index).a > split - .5 * _Threshold;
                if (own != (_Layer > .5)) discard;
                return float4(own ? Picture(uv) : FromDisplay(Sample(_Back, uv).rgb), 1);
            }
            ENDHLSL
        }

        Pass {
            Name "FrontMesh"
            ZTest LEqual ZWrite On
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; float split : TEXCOORD1; };
            float4 CellAt(float2 index) { return Sample(_Cells, (clamp(index, 0, _Grid - 1) + .5) / _Grid); }
            Varyings vert(uint id : SV_VertexID) {
                uint index = id / 6, columns = (uint)_Grid.x;
                float2 cellIndex = float2(index % columns, index / columns), corner = cellIndex + QuadCorner(id % 6);
                float2 uv = min(corner * _CellSize, 1);
                float4 cell = CellAt(cellIndex);
                float depth = DepthOf(Sample(_Refined, uv));
                Varyings output;
                output.split = cell.b > .5 ? (cell.r + cell.g) * .5 : -1;
                float4 a = CellAt(corner - 1), b = CellAt(corner - float2(0, 1)), c = CellAt(corner - float2(1, 0)), d = CellAt(corner);
                float low = min(min(a.r, b.r), min(c.r, d.r)), high = max(max(a.g, b.g), max(c.g, d.g)), clearly = high - .15 * (high - low);
                if (max(max(a.b, b.b), max(c.b, d.b)) > .5 && (cell.b > .5 || cell.g >= clearly) && depth < clearly) depth = high;
                output.uv = uv;
                output.position = Project(uv, depth, 0);
                return output;
            }
            float4 frag(Varyings input) : SV_Target {
                if (input.split >= 0 && DepthOf(Sample(_Refined, input.uv)) < input.split) discard;
                return float4(Picture(input.uv), 1);
            }
            ENDHLSL
        }
    }
}
