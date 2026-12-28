// A browser never reports a cancelled animation as an unhandled rejection: the standard marks its `finished` promise as
// handled (Web Animations, "cancel an animation"). happy-dom 21 leaves that out, so every Svelte transition stopped half way
// would fail the run. A test that waits for `finished` itself still gets the rejection.
const element = globalThis.Element?.prototype;
const animate = element?.animate;
if (animate) {
  element.animate = function (this: Element, ...args: Parameters<Element['animate']>) {
    const animation = animate.apply(this, args);
    animation.finished?.catch(() => {});
    return animation;
  };
}
export {};
