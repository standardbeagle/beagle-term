<script lang="ts">
  /**
   * A project's or desktop's name in the rail, in the two parts it may be cut or broken between (`nameParts`). On one
   * line the first part loses its end and the second its start, each keeping its share of the room. With `wrap` the second
   * part goes to a line of its own when both do not fit, and `more` (how many others there are) is said after it.
   */
  import { nameParts } from '$lib/utils/rail-fit';

  let { name, wrap = false, more = 0 }: { name: string; wrap?: boolean; more?: number } = $props();
  const [head, tail] = $derived(nameParts(name));
</script>

<span class="rn" class:wrap class:spaced={/\s$/.test(head)}><span class="ph">{head}</span>{#if tail}<span class="pt"><bdi>{tail}</bdi></span>{/if}{#if more > 0}<span class="pm">{` +${more}`}</span>{/if}</span>

<style>
  .rn { display: flex; min-width: 0; white-space: nowrap; }
  /* The space a part ends with is not drawn: it must not cost a name its last letter at a line's end. */
  .spaced { column-gap: var(--word-gap, 0.3em); }
  .ph, .pt { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .ph { flex: 1 1 40%; max-width: max-content; }
  .pt { flex: 1 1 60%; max-width: max-content; direction: rtl; text-align: left; }
  .pm { flex: none; margin-left: var(--word-gap, 0.3em); }
  .spaced .pm { margin-left: 0; }
  .wrap { flex-wrap: wrap; }
  .wrap .ph, .wrap .pt { flex: 0 1 auto; max-width: 100%; }
</style>
