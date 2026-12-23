import { Show, createSignal, onCleanup, onMount } from 'solid-js';
import { SpinePlayer } from '@esotericsoftware/spine-player';
import '@esotericsoftware/spine-player/dist/spine-player.css';

interface TouchPair {
  idle: string;
  touchA: string;
  touchM?: string;
}

const FRAME_MS = 1000 / 30;

export function AronaSpine(props: { class?: string; onInteract?: () => void }) {
  let host!: HTMLDivElement;
  const [failed, setFailed] = createSignal(false);
  let player: SpinePlayer | undefined;
  let idleAnims: string[] = [];
  let touchPairs: TouchPair[] = [];
  let bgAnim = '';
  let idleIdx = 0;
  let reactIdx = 0;
  let resizeTimer: number | undefined;

  onMount(() => {
    // SpinePlayer redraws on every monitor refresh, even while paused, so its loop is replaced by one that is capped and really stops.
    let drawNow: (() => void) | undefined;
    let raf = 0;
    let last = 0;
    let focused = true;
    const tick = (now: number) => {
      raf = requestAnimationFrame(tick);
      if (now - last < FRAME_MS - 2) return;
      last = now;
      drawNow?.();
    };
    const pause = () => { cancelAnimationFrame(raf); raf = 0; };
    const play = () => { if (!raf && focused && !document.hidden) raf = requestAnimationFrame(tick); };
    const onResize = () => {
      pause();
      window.clearTimeout(resizeTimer);
      resizeTimer = window.setTimeout(play, 150);
    };
    const onVis = () => (document.hidden ? pause() : play());
    const onBlur = () => { focused = false; pause(); };
    const onFocus = () => { focused = true; play(); };
    window.addEventListener('resize', onResize, { passive: true });
    document.addEventListener('visibilitychange', onVis);
    window.addEventListener('blur', onBlur);
    window.addEventListener('focus', onFocus);

    try {
      player = new SpinePlayer(host, {
        binaryUrl: '/arona-spine/arona_workpage_daytime_2.skel',
        atlasUrl: '/arona-spine/arona_workpage_daytime_2.atlas',
        alpha: true,
        backgroundColor: '#00000000',
        premultipliedAlpha: false,
        showControls: false,
        showLoading: false,
        interactive: false,
        defaultMix: 0.25,
        preserveDrawingBuffer: false,
        viewport: { padLeft: '0%', padRight: '0%', padTop: '0%', padBottom: '0%' },
        success: (p) => {
          const all = p.skeleton?.data.animations.map((a) => a.name) ?? [];
          const animSet = new Set(all);

          bgAnim = all.find((n) => /background/i.test(n)) ?? '';
          // Real idle poses (e.g. Idle_01, Idle_02, Idle_03, Idle_11, Idle_12, Idle_00) excluding Dummy, background, and Touch tracks.
          idleAnims = all.filter((n) => /^Idle_\d+$/i.test(n));
          // Prefer awake pose (Idle_01) first if available, else first idle.
          const awakeIdx = idleAnims.findIndex((n) => /^Idle_01$/i.test(n));
          if (awakeIdx > 0) {
            const [awake] = idleAnims.splice(awakeIdx, 1);
            idleAnims.unshift(awake);
          }
          if (idleAnims.length === 0) {
            idleAnims = all.filter((n) => !/dummy|background|_M$/i.test(n));
          }

          touchPairs = all
            .filter((n) => /_Touch_A$/i.test(n))
            .map((touchA) => {
              const base = touchA.replace(/_Touch_A$/i, '');
              const touchM = animSet.has(`${base}_Touch_M`) ? `${base}_Touch_M` : undefined;
              const idle = animSet.has(base) ? base : (idleAnims[0] ?? '');
              return { idle, touchA, touchM };
            });

          if (p.animationState) {
            p.animationState.clearTracks();
            p.skeleton?.setToSetupPose();
            if (idleAnims[0]) p.animationState.setAnimation(0, idleAnims[0], true);
            if (bgAnim) p.animationState.setAnimation(2, bgAnim, true);
          }
        },
        error: () => setFailed(true),
      });
      const loop = player as unknown as { drawFrame: (requestNext?: boolean) => void };
      const draw = loop.drawFrame.bind(player);
      drawNow = () => draw(false);
      loop.drawFrame = () => {};
      play();
    } catch {
      setFailed(true);
    }

    onCleanup(() => {
      pause();
      window.clearTimeout(resizeTimer);
      window.removeEventListener('resize', onResize);
      document.removeEventListener('visibilitychange', onVis);
      window.removeEventListener('blur', onBlur);
      window.removeEventListener('focus', onFocus);
      player?.dispose();
    });
  });

  const interact = () => {
    const state = player?.animationState;
    if (state) {
      if (touchPairs.length > 0) {
        const pair = touchPairs[reactIdx % touchPairs.length];
        reactIdx += 1;
        state.setAnimation(0, pair.touchA, false);
        state.addAnimation(0, pair.idle || idleAnims[0], true, 0);
        if (pair.touchM) {
          state.setAnimation(1, pair.touchM, false);
          state.addEmptyAnimation(1, 0.2, 0);
        } else {
          state.clearTrack(1);
        }
      } else if (idleAnims.length > 1) {
        idleIdx = (idleIdx + 1) % idleAnims.length;
        state.setAnimation(0, idleAnims[idleIdx], true);
      }
    }
    props.onInteract?.();
  };

  return (
    <Show
      when={!failed()}
      fallback={
        <img
          src="/game-ui/Image_Char_Arona.png"
          alt="Arona"
          onClick={interact}
          class="size-40 cursor-pointer rounded-full border-4 border-white shadow-lg transition hover:scale-105"
        />
      }
    >
      <div
        ref={host}
        onClick={interact}
        class={props.class ?? 'arona-spine-host h-[260px] w-full max-w-[460px] shrink-0 cursor-pointer select-none overflow-hidden rounded-xl shadow-md sm:h-[290px] lg:h-[310px] lg:w-[500px]'}
      />
    </Show>
  );
}
