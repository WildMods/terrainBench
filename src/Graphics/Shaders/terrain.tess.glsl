#version 420 core
#extension GL_ARB_shading_language_420pack: require
layout (quads, equal_spacing, ccw) in;
layout (binding = 0) uniform sampler2DArray heightTex;
uniform mat4 matModel;
uniform mat4 matView;
uniform mat4 matProjection;

layout (binding = 3) uniform sampler2D coverageTex;
uniform int mask;
uniform int eyeIdx;
uniform int minDist;
uniform int maxDist;

in ivec3 uvOffset[];
in int tileIndex[];

#define WORLD_HEIGHT 800.0

out VertexData {
    vec3 uv;
    vec2 posInTile;
    int shouldCull;
}outData;

// Copied from vertex shader
// De-interleave the low 16 bits to get an 8-bit X/Z coordinate
ivec2 idxToGridPos(int idx) {
    ivec2 pos = ivec2(0);
    for (int i = 0; i < 16; i+= 2) {
        pos.y <<= 1;
        pos.y |= ((idx >> 15) & 1);
        idx <<= 1;

        pos.x <<= 1;
        pos.x |= ((idx >> 15) & 1);
        idx <<= 1;
    }
    return pos;
}

int manhattanDist(ivec2 a, ivec2 b) {
    ivec2 d = abs(a - b);
    return d.x + d.y;
}

// Check if a vertex belongs to a low-res tile that should be culled to make
// room for a higher-res one
int cull_by_coverage(int idx, vec2 posInTile) {
    int lod = idx >> 16;
    // Figure out this pixel's position within the level 8 tile grid
    int sizeofThisTile = (1 << (8 - lod));
    int index = idx & 0xFFFF;
    index <<= (2 * (8 - lod)); // Convert to index in the level 8 grid
    ivec2 lvl8Pos = (idxToGridPos(index) + ivec2(posInTile.yx));
    
    int dist = manhattanDist(idxToGridPos(eyeIdx), lvl8Pos);
    if (dist < minDist || dist > maxDist) {
        return 1; // Cull it
    }

    // Don't draw this part of the tile if a higher-res tile has already been drawn here
    int lodBit = lod - 1;
    int lodCoverage = int(texelFetch(coverageTex, lvl8Pos, 0).r * 255.0);
    // If the value isn't 1 after shifting, that means a higher LOD bit is
    // present (i.e. there is a higher-quality tile available), and/or our LOD
    // bit is unset.
    if (((lodCoverage & mask) >> lodBit) != 1) {
        return 1;
    }
    
    return 0;
}

ivec3 quadInterpolate3i(ivec3 v00, ivec3 v01, ivec3 v10, ivec3 v11, vec2 interp) {
    // Interpolate horizontally
    vec3 t0 = mix(vec3(v00), vec3(v01), interp.x);
    vec3 t1 = mix(vec3(v10), vec3(v11), interp.x);
    // Interpolate vertically
    ivec3 res = ivec3(round(mix(t0, t1, interp.y)));
    return res;
}

vec3 quadInterpolate3(vec3 v00, vec3 v01, vec3 v10, vec3 v11, vec2 interp) {
    // Interpolate horizontally
    vec3 t0 = mix(v00, v01, interp.x);
    vec3 t1 = mix(v10, v11, interp.x);
    // Interpolate vertically
    vec3 res = mix(t0, t1, interp.y);
    return res;
}

void main() {
    // get patch coordinate
    int idx = tileIndex[0];
    int lod = idx >> 16;
    int sizeofThisTile = (1 << (8 - lod));

    ivec3 texelUV = quadInterpolate3i(uvOffset[0], uvOffset[1], uvOffset[2], uvOffset[3], gl_TessCoord.xy);
    ivec3 texelInTile = texelUV & 0xFF; // Grab only position within the tile

    outData.posInTile = vec2((texelInTile).yx) / float(0xFF) * sizeofThisTile;
    outData.shouldCull = cull_by_coverage(idx, outData.posInTile);

    outData.uv = vec3(texelUV) / vec3(256, 256, 1);
    float height = texelFetch(heightTex, texelUV, 0).x;

    // Interpolate position across patch
    vec3 p00 = gl_in[0].gl_Position.xyz;
    vec3 p01 = gl_in[1].gl_Position.xyz;
    vec3 p10 = gl_in[2].gl_Position.xyz;
    vec3 p11 = gl_in[3].gl_Position.xyz;
    vec3 p = quadInterpolate3(p00, p01, p10, p11, gl_TessCoord.xy);
    
    // Pre-multiply these to increase the chance of the work being done while waiting on the texture fetch
    mat4 mvp = matProjection * matView * matModel;
    
    p.y += height * WORLD_HEIGHT;

    gl_Position = mvp * vec4(p, 1);
}
