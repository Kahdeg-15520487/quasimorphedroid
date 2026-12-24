#!/usr/bin/env python3
"""Undo the Direct3D-only decisions baked into the GLES3 programs that pmunity translated from
Direct3D 11 bytecode (port/convert.sh, `shaders.from = d3d11`). Run on the converted Android data,
in place. Idempotent.

Unity compiles HLSL once per graphics API, and some library code picks its path with
`UNITY_UV_STARTS_AT_TOP` / `UNITY_REVERSED_Z` at compile time. A Windows build only carries the
Direct3D 11 compile, so the translated GLSL keeps Direct3D's choices. pmunity already undoes the
Core RP full-screen triangle flip (`uv-origin`); `tools/shader_audit.py` + a read of every
program found two more kinds that change the picture on GLES:

1. ndc-uv. Core RP's `ComputeNormalizedDeviceCoordinates` (and ProPixelizer's full-screen
   triangle) turn clip space into texture space as `uv = ndc * (0.5, -0.5) + 0.5` under
   UNITY_UV_STARTS_AT_TOP: Direct3D renders into textures with a flipped projection, GL does not.
   On GLES every such lookup is vertically mirrored. Used by URP 2D's light shaders
   (Light2D-Shape/-Point and their volumetric variants: the screen-space normal map and 2D shadow
   texture lookups) and by ProPixelizer's Pixelization Map / ApplyPixelizationMap /
   AfterPixelizationOutline passes. Fix: `vec2(0.5, -0.5)` -> `vec2(0.5, 0.5)` on a vertex-stage
   line whose operand is clip.xy / clip.w or the gl_VertexID full-screen position.

2. reversed-z. Direct3D uses a reversed depth buffer (near = 1, far = 0); GLES does not (near = 0).
   Code that compares or manipulates raw depth was compiled for the reversed range, e.g.
   ProPixelizer's ortho Pixelization Map keeps the candidate with the smallest -depth (on GLES the
   farthest pixel, not the nearest) and ApplyPixelizationMap writes the larger of two depths (the
   farther one). Fix: such a fragment stage sees exactly what it saw on Direct3D - every depth
   texture read becomes `1 - d`, every gl_FragDepth write `1 - x`, and `_ZBufferParams` (set by the
   engine for the running API) becomes Direct3D's reversed form derived from it, so linearised
   depths come out the same. Pure depth copies (CopyDepth, BlitCopyDepth, ...) are left alone:
   they must keep the GL values they copy (also into colour targets other passes read).

3. light arrays. The D3D11 compile is the desktop URP variant, MAX_VISIBLE_LIGHTS = 256:
   four `vec4[256]` additional-light uniform arrays (1024 vectors before anything else) plus
   `_AdditionalLightsCookieAtlasUVRects[256]`, `_AdditionalLightsLightTypes[256]` and
   `hlslcc_mtx4x4_AdditionalLightsWorldToLights[1024]` (= 256 matrices) in the cookie/shadow
   variants. GLES has hard fragment uniform-vector limits (ES3 minimum 224; Adreno 1024) and the
   Android URP runtime never sends more than maxVisibleAdditionalLights = 16 (GLES3 built for ES3.0)
   or 32 (other GLES3), see UniversalRenderPipeline.maxVisibleAdditionalLights. The desktop arrays
   fail the program link on Adreno even though ANGLE/SwiftShader accepts them - every URP/Lit mesh
   (spaceship, engine, cutscene models) disappears while custom-shader planets still draw.
   Fix: size the light arrays for 32 lights (and 32 world-to-light matrices = [128] vec4).

    python port/shaderfix.py <Data dir> [--dry-run]
"""
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, '..', 'tools', 'portmaster-unity', 'convert'))
from pmunity.shaders import blob as B  # noqa: E402
from pmunity.shaders import convert as C  # noqa: E402
from pmunity.shaders import glsl  # noqa: E402
from pmunity.unity_io import Loaded, NotOneSerializedFile  # noqa: E402

MARK = '/*pm-shaderfix*/'
LIGHT_ARRAYS = 32          # UniversalRenderPipeline.maxVisibleAdditionalLights is 16 or 32 on Android GLES3
LIGHT_ARRAY = re.compile(
    r'(\b(?:_AdditionalLightsPosition|_AdditionalLightsColor|_AdditionalLightsAttenuation|'
    r'_AdditionalLightsSpotDir|_AdditionalLightsCookieAtlasUVRects|_AdditionalLightsLightTypes)'
    r'\s*\[\s*)256(\s*\])')
WORLD_TO_LIGHTS = re.compile(r'(\bhlslcc_mtx4x4_AdditionalLightsWorldToLights\s*\[\s*)1024(\s*\])')
DEPTH_SAMPLERS = ('_CameraDepthTexture', '_SourceDepthTexture', '_SceneDepthTexture', '_CameraDepthAttachment',
                  '_InputDepthTexture', '_DepthTex', '_Depth')
# shaders whose depth reads only copy depth somewhere (to the depth buffer or a colour target)
COPY_SHADERS = re.compile(r'CopyDepth|BlitCopyWithDepth|BlitToDepth|CoreBlitColorAndDepth')

NDC_UV = re.compile(r'^(\s*[\w.]+ = )(u_xlat\d+)(\.\w+)?( \* )(vec2\(0\.5, -0\.5\)|vec4\(0\.5, -0\.5, 0\.5, -0\.5\))'
                    r'( \+ vec[24]\(0\.5(?:, 0\.5)+\);)', re.M)
SAMPLE = re.compile(r'\b(texture|textureLod|texelFetch|textureGrad)\((%s)\s*,' % '|'.join(DEPTH_SAMPLERS))
FRAG_DEPTH = re.compile(r'^(\s*gl_FragDepth = )(.+);$', re.M)
# the serialized files a player build keeps shaders in
SHADER_FILES = re.compile(r'^(globalgamemanagers(\.assets)?|level\d+|sharedassets\d+\.assets|resources\.assets|unity_builtin_extra)$')
MAIN = re.compile(r'void main\(\)\n\{\n')


def _is_ndc(stage, var):
    """var holds clip.xy / clip.w, or the full-screen triangle's clip-space position."""
    v = re.escape(var)
    return bool(re.search(r'^\s*%s(\.\w+)? = %s\.\w+ / %s\.ww+;' % (v, v, v), stage, re.M) or
                re.search(r'^\s*gl_Position\.xy = %s\.xy;' % v, stage, re.M) and 'gl_VertexID' in stage)


def fix_vertex(src):
    n = 0

    def sub(m):
        nonlocal n
        if not _is_ndc(src, m.group(2)):
            return m.group(0)
        n += 1
        flipped = m.group(5).replace('-0.5', '0.5')
        return f'{m.group(1)}{m.group(2)}{m.group(3) or ""}{m.group(4)}{flipped}{m.group(6)} {MARK}'
    return NDC_UV.sub(sub, src), n


def _wrap_calls(src):
    """`texture(<depth sampler>, ...)` -> `(vec4(1.0) - texture(...))`, parentheses balanced."""
    out, pos, n = [], 0, 0
    for m in SAMPLE.finditer(src):
        if m.start() < pos:
            continue
        depth, i = 0, src.index('(', m.start())
        while i < len(src):
            if src[i] == '(':
                depth += 1
            elif src[i] == ')':
                depth -= 1
                if depth == 0:
                    break
            i += 1
        out.append(src[pos:m.start()])
        out.append(f'(vec4(1.0) - {src[m.start():i + 1]})')
        pos, n = i + 1, n + 1
    out.append(src[pos:])
    return ''.join(out), n


def fix_fragment(src):
    if not SAMPLE.search(src):
        return src, 0
    src, n = _wrap_calls(src)
    src = FRAG_DEPTH.sub(lambda m: f'{m.group(1)}1.0 - ({m.group(2)}); {MARK}', src)
    if '_ZBufferParams' in src:
        body = src.split('void main()', 1)
        body[1] = re.sub(r'\b_ZBufferParams\b', 'pm_ZBufferParamsRev', body[1])
        src = 'void main()'.join(body)
        src = MAIN.sub('void main()\n{\n    vec4 pm_ZBufferParamsRev = vec4(_ZBufferParams.y - 1.0, 1.0, '
                       '(_ZBufferParams.y - 1.0) * (_ZBufferParams.w / _ZBufferParams.y), '
                       f'_ZBufferParams.w / _ZBufferParams.y); {MARK}\n', src, count=1)
    return src.replace('void main()\n', f'void main() {MARK}\n', 1), n


def fix_light_arrays(src):
    """Desktop URP additional-light uniform arrays -> Android's <= 32 visible lights."""
    src, n1 = LIGHT_ARRAY.subn(lambda m: f'{m.group(1)}{LIGHT_ARRAYS}{m.group(2)}', src)
    src, n2 = WORLD_TO_LIGHTS.subn(lambda m: f'{m.group(1)}{LIGHT_ARRAYS * 4}{m.group(2)}', src)
    return src, n1 + n2


def fix_program(code, shader):
    stats = {}
    code, n = fix_light_arrays(code)
    if n:
        stats['light-arrays'] = n
    if MARK in code:
        return code, stats
    out, pos = [], 0
    for stage, a, b in glsl.stage_blocks(code):
        body = code[a:b]
        if stage == 'VERTEX':
            body, n = fix_vertex(body)
            key = 'ndc-uv'
        elif stage == 'FRAGMENT' and not COPY_SHADERS.search(shader):
            body, n = fix_fragment(body)
            key = 'reversed-z'
        else:
            n = 0
        if n:
            stats[key] = stats.get(key, 0) + n
        out += [code[pos:a], body]
        pos = b
    out.append(code[pos:])
    return ''.join(out), stats


def fix_shader(tree):
    if B.PLATFORM_GLES3PLUS not in tree['platforms']:
        return {}
    name = tree['m_ParsedForm']['m_Name']
    blobs = B.ShaderBlobs(tree)
    entries = C.platform_entries(tree, B.PLATFORM_GLES3PLUS, blobs)
    total = {}
    for e in entries:
        if not isinstance(e, B.Entry) or not e.code or e.gpu_type not in (B.GPU_GLES3, B.GPU_GLES31):
            continue
        code, stats = fix_program(e.code.decode('utf-8'), name)
        if stats:
            e.code = code.encode('utf-8')
            for k, v in stats.items():
                total[k] = total.get(k, 0) + v
            total['programs'] = total.get('programs', 0) + 1
    if total:
        blobs.set_entries(B.PLATFORM_GLES3PLUS, entries, blobs.segments(B.PLATFORM_GLES3PLUS))
        blobs.store()
    return total


def main():
    if len(sys.argv) < 2:
        raise SystemExit(__doc__)
    data, dry = sys.argv[1], '--dry-run' in sys.argv
    grand = {}
    for root, _, files in os.walk(data):
        for f in sorted(files):
            path = os.path.join(root, f)
            if not SHADER_FILES.match(f):
                continue
            try:
                lf = Loaded(path)
            except (NotOneSerializedFile, Exception):
                continue
            if not hasattr(lf.sf, 'objects'):
                lf.close()
                continue
            changed = 0
            for pid, o in lf.objects('Shader'):
                t = o.read_typetree()
                stats = fix_shader(t)
                if stats:
                    changed += 1
                    print(f'{os.path.relpath(path, data)}: {t["m_ParsedForm"]["m_Name"]}: {stats}')
                    for k, v in stats.items():
                        grand[k] = grand.get(k, 0) + v
                    if not dry:
                        o.save_typetree(t)
            if changed and not dry:
                data_bytes = lf.save()
                lf.close()
                tmp = path + '.tmp'
                with open(tmp, 'wb') as fh:
                    fh.write(data_bytes)
                os.replace(tmp, path)
            else:
                lf.close()
    print('shaderfix:', grand or 'nothing to do', '(dry run)' if dry else '')


if __name__ == '__main__':
    main()
