<script lang="ts">
  /** git was cut off while it changed files. BeagleTerm only says so: what is on disk can be the user's own work. */
  import { count, type Unfinished } from './git-history';

  let { unfinished }: { unfinished: Unfinished } = $props();
  const more = $derived(unfinished.fileCount - unfinished.files.length);
  const stash = $derived(unfinished.stash?.slice(0, 10));
</script>

<div class="unfinished" role="status">
  {#if unfinished.onTop}
    <p><strong>BeagleTerm was stopped while changed files were on their way into a commit, or back.</strong></p>
    <p>
      Nothing is lost. {unfinished.branch} ends with a commit <code>{unfinished.onTop.slice(0, 10)}</code> that holds those files, and
      they are on disk too. To make them uncommitted again, in a terminal: <code>git reset --soft HEAD~1</code>. It changes no file, and
      those files are then staged, with everything you had staged. Of a file with chosen changes, only those are staged, and the rest is on disk. If git has files half changed, <code>git status</code> shows them.
    </p>
  {:else if unfinished.stack.length}
    <p><strong>git was stopped while it moved the branches of a stack.</strong></p>
    <p>
      {#if unfinished.branchMoved}
        {unfinished.branch} has its new commits, but {unfinished.stack.join(', ')} did not move along and still
        {unfinished.stack.length === 1 ? 'has its' : 'have their'} earlier ones.
      {:else}
        {unfinished.branch} still has its earlier commits, but {unfinished.stack.join(', ')} moved to the new ones.
      {/if}
      The restore points in the git status panel keep where each branch was. This note goes when that is put right, or after a day.
    </p>
  {:else}
  <p><strong>git was stopped while it changed files on disk.</strong></p>
  {#if unfinished.fileCount > 0}
    <p>
      {unfinished.branch} still has its earlier commits, and the restore point <code>{unfinished.restorePoint}</code> keeps them too.
      But {count(unfinished.fileCount, 'file is', 'files are')} not as {unfinished.branch} has {unfinished.fileCount === 1 ? 'it' : 'them'}:
      {unfinished.files.join(', ')}{more > 0 ? ` and ${count(more, 'more file')}` : ''}.
    </p>
    <p>
      BeagleTerm leaves them alone, because your own changes can be among them. Stop programs that write into this folder,
      such as a build. Then, in a terminal in the top folder of the repository:
    </p>
    <ul>
      <li><code>git status</code> shows what is there.</li>
      <li>
        <code>git stash push --include-untracked -m {unfinished.stashName}</code> puts everything that is not committed aside, your
        own changes too, but no ignored files. This note then shows how to get your own changes back.
      </li>
      <li><code>git restore --staged PATH</code> is for a submodule in the list, which a stash leaves out.</li>
    </ul>
    <p>
      If git says that <code>index.lock</code> exists and no git is running there, delete that file first. An ignored file in the
      list above can be one that git wrote: if you do not know it, move it away.
    </p>
  {/if}
  {#if stash}
    <p>
      The stash <code>{unfinished.stashName}</code> has what you put aside.{unfinished.fileCount === 0 ? ` The folder is as ${unfinished.branch} has it, apart from what you changed since.` : ''}
      To get your own changes back, in a terminal in the top folder of the repository:
    </p>
    <ul>
      <li><code>git restore --overlay --source={stash} -- FILE</code> for a file that git knew. It replaces the FILE that is there.</li>
      <li><code>git restore --overlay --source="{stash}^3" -- FILE</code> for a file that was new to git. If one of the two does not find a file, try the other.</li>
    </ul>
    <p>When you have everything back, drop that stash in the Stash tab of the git status panel. This note goes when the preview is worked out again after that.</p>
  {/if}
  {/if}
</div>

<style>
  .unfinished { margin: 0 0 10px; padding: 6px 10px; border: 1px solid var(--intent-warning); border-radius: 4px; }
  p { margin: 4px 0; }
  ul { margin: 4px 0; padding-left: 20px; }
  code { overflow-wrap: anywhere; }
</style>
