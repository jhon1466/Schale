import { Show, createSignal, onCleanup, onMount } from 'solid-js';
import {
  AnimationState, AnimationStateData, AtlasAttachmentLoader, GLTexture, ManagedWebGLRenderingContext, Physics,
  ResizeMode, SceneRenderer, Skeleton, SkeletonBinary, TextureAtlas, Vector2, type Bone,
} from '@esotericsoftware/spine-player';

const DIR = '/arona-spr/arona_spr';
const FRAME_MS = 1000 / 30;
// Head-to-skirt crop of the model, in skeleton units.
const VIEW = { x: 20, y: 830, w: 760, h: 1010 };
const FACES = ['02', '05', '11', '12'];

/** Arona's in-game character sprite: she breathes, follows the cursor and reacts to clicks and head pats. */
export function AronaSprite(props: { class?: string; onInteract?: () => void }) {
  let canvas!: HTMLCanvasElement;
  const [failed, setFailed] = createSignal(false);
  const [ready, setReady] = createSignal(false);
  let disposed = false;
  let dispose = () => {};

  async function start() {
    const [skel, atlasText, image] = await Promise.all([
      fetch(`${DIR}.skel`).then((r) => r.arrayBuffer()),
      fetch(`${DIR}.atlas`).then((r) => r.text()),
      fetch(`${DIR}.webp`).then((r) => r.blob()).then((b) => createImageBitmap(b, { premultiplyAlpha: 'premultiply' })),
    ]);
    if (disposed) return image.close();

    const ctx = new ManagedWebGLRenderingContext(canvas, { alpha: true, premultipliedAlpha: true, antialias: false, powerPreference: 'low-power' });
    const renderer = new SceneRenderer(canvas, ctx, false);
    const atlas = new TextureAtlas(atlasText);
    atlas.pages[0].setTexture(new GLTexture(ctx, image));

    const data = new SkeletonBinary(new AtlasAttachmentLoader(atlas)).readSkeletonData(new Uint8Array(skel));
    const skeleton = new Skeleton(data);
    const mix = new AnimationStateData(data);
    mix.defaultMix = 0.2;
    const state = new AnimationState(mix);
    state.setAnimation(0, 'Idle_01', true);

    const eyes = skeleton.findBone('Touch_Eye_Key');
    const head = skeleton.findBone('Touch_Point_Key');
    const look = { x: 0, y: 0, tx: 0, ty: 0 };
    const pat = { x: 0, y: 0, tx: 0, ty: 0 };
    const local = new Vector2();
    const nudge = (bone: Bone | null, v: typeof look, k: number) => {
      v.x += (v.tx - v.x) * k;
      v.y += (v.ty - v.y) * k;
      if (!bone?.parent) return;
      // The offsets are in screen space; the head bone is rotated.
      const { a, b, c, d } = bone.parent;
      const det = a * d - b * c || 1;
      local.set((v.x * d - v.y * b) / det, (v.y * a - v.x * c) / det);
      bone.x = bone.data.x + local.x;
      bone.y = bone.data.y + local.y;
    };

    let raf = 0;
    let last = 0;
    let blinkAt = 3000;
    const draw = (now: number) => {
      raf = requestAnimationFrame(draw);
      const elapsed = now - last;
      if (elapsed < FRAME_MS - 2 || canvas.clientHeight < 40) return;
      last = now;
      const dt = Math.min(elapsed / 1000, 0.1);
      if (now > blinkAt) {
        blinkAt = now + 2500 + Math.random() * 3500;
        if (!patting) {
          state.setAnimation(1, 'Eye_Close_01', false).mixDuration = 0.05;
          state.addEmptyAnimation(1, 0.1, 0.12);
        }
      }
      state.update(dt);
      state.apply(skeleton);
      nudge(eyes, look, Math.min(1, dt * 8));
      nudge(head, pat, Math.min(1, dt * 12));
      skeleton.update(dt);
      skeleton.updateWorldTransform(Physics.update);

      renderer.resize(ResizeMode.Expand);
      const cam = renderer.camera;
      cam.position.x = VIEW.x;
      cam.position.y = VIEW.y;
      cam.zoom = Math.max(VIEW.w / canvas.width, VIEW.h / canvas.height);
      cam.update();
      const gl = ctx.gl;
      gl.clearColor(0, 0, 0, 0);
      gl.clear(gl.COLOR_BUFFER_BIT);
      renderer.begin();
      renderer.drawSkeleton(skeleton, true);
      renderer.end();
    };
    const play = () => { if (!raf && !document.hidden) { last = performance.now(); raf = requestAnimationFrame(draw); } };
    const pause = () => { cancelAnimationFrame(raf); raf = 0; };

    // ── interaction ──
    let patting = false;
    let from: { x: number; y: number } | undefined;
    let moved = false;
    let queued = false;
    const onMove = (e: PointerEvent) => {
      if (from) {
        const dx = e.clientX - from.x, dy = e.clientY - from.y;
        if (!moved && Math.hypot(dx, dy) > 6) {
          moved = patting = true;
          look.tx = look.ty = 0;
          state.setAnimation(1, 'Pat_01_A', false);
          state.setAnimation(2, 'Pat_01_M', false);
        }
        pat.tx = Math.max(-60, Math.min(60, dx * 1.5));
        pat.ty = Math.max(-40, Math.min(40, -dy * 1.5));
        return;
      }
      // Reading layout once per frame is enough, whatever the mouse's polling rate.
      if (queued || !raf) return;
      queued = true;
      const { clientX, clientY } = e;
      requestAnimationFrame(() => {
        queued = false;
        const r = canvas.getBoundingClientRect();
        const dx = clientX - (r.left + r.width / 2), dy = r.top + r.height * 0.4 - clientY;
        const len = Math.hypot(dx, dy) || 1;
        const reach = Math.min(1, len / 260) * 90;
        look.tx = (dx / len) * reach;
        look.ty = (dy / len) * reach;
      });
    };
    const onDown = (e: PointerEvent) => {
      if (e.button) return;
      from = { x: e.clientX, y: e.clientY };
      moved = false;
      canvas.setPointerCapture(e.pointerId);
    };
    const onUp = (e: PointerEvent) => {
      if (!from) return;
      from = undefined;
      pat.tx = pat.ty = 0;
      if (patting) {
        patting = false;
        state.setAnimation(1, 'PatEnd_01_A', false);
        state.addEmptyAnimation(1, 0.2, 0);
        state.setAnimation(2, 'PatEnd_01_M', false);
        state.addEmptyAnimation(2, 0.2, 0);
      } else if (e.type === 'pointerup') {
        state.setAnimation(3, FACES[Math.floor(Math.random() * FACES.length)], false);
        state.addEmptyAnimation(3, 0.2, 2.5);
        props.onInteract?.();
      }
    };
    const onVis = () => (document.hidden ? pause() : play());

    window.addEventListener('pointermove', onMove, { passive: true });
    canvas.addEventListener('pointerdown', onDown);
    canvas.addEventListener('pointerup', onUp);
    canvas.addEventListener('pointercancel', onUp);
    // Nothing is drawn while the window is in the background, e.g. while playing.
    window.addEventListener('blur', pause);
    window.addEventListener('focus', play);
    document.addEventListener('visibilitychange', onVis);

    dispose = () => {
      pause();
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('blur', pause);
      window.removeEventListener('focus', play);
      document.removeEventListener('visibilitychange', onVis);
      renderer.dispose();
      atlas.dispose();
      ctx.dispose();
      ctx.gl.getExtension('WEBGL_lose_context')?.loseContext();
    };
    setReady(true);
    play();
  }

  onMount(() => {
    // Let the panel paint first.
    const timer = window.setTimeout(() => void start().catch((e) => { console.error('Arona sprite', e); dispose(); dispose = () => {}; setFailed(true); }), 300);
    onCleanup(() => { disposed = true; clearTimeout(timer); dispose(); });
  });

  return (
    <div class={props.class}>
      <Show when={!failed()} fallback={<img src="/game-ui/Image_Char_Arona2.png" alt="Arona" onClick={() => props.onInteract?.()} class="mx-auto h-full cursor-pointer object-contain"/>}>
        <canvas ref={canvas} role="img" aria-label="Arona" class={`block size-full cursor-pointer touch-none transition-opacity duration-300 ${ready() ? 'opacity-100' : 'opacity-0'}`}/>
      </Show>
    </div>
  );
}
