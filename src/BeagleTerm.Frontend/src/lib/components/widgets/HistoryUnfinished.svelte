<script lang="ts">
  /** git was cut off while it changed files. BeagleTerm only says so: what is on disk can be the user's own work. */
  import { count, type Unfinished } from './git-history';

  let { unfinished }: { unfinished: Unfinished } = $props();
  // A name of its own: an older stash must never be taken for this one.
  const stash = $derived(`beagle-${unfinished.restorePoint.split('/')[3] ?? 'apply'}`);
  const more = $derived(unfinished.fileCount - unfinished.files.length);
</script>

<div class="unfinished" role="status">
  <p>
    <strong>git was stopped while it changed files on disk.</strong>
    {unfinished.branch} still has its earlier commits, and the restore point <code>{unfinished.restorePoint}</code> keeps them too.
    But {count(unfinished.fileCount, 'file is', 'files are')} not as {unfinished.branch} has {unfinished.fileCount === 1 ? 'it' : 'them'}:
    {unfinished.files.join(', ')}{more > 0 ? ` and ${count(more, 'more file')}` : ''}.
  </p>
  <p>
    BeagleTerm leaves them alone, because your own changes can be among them. Stop programs that write into this folder,
    such as a build, and use a terminal in the top folder of the repository:
  </p>
  <ul>
    <li><code>git status</code> shows what is there.</li>
    <li>
      <code>git stash push --include-untracked -m {stash}</code> puts everything that is not committed aside, your own changes
      too, but no ignored files. If git reports an error, nothing was put aside: do not go on with the next step.
    </li>
    <li>Then the folder matches {unfinished.branch} again, and you can apply again.</li>
    <li>
      <code>git restore --source='stash^&#123;/{stash}&#125;' -- FILE</code> takes one file with your own changes back out, and
      replaces the FILE that is there. For a file that was new to git:
      <code>git restore --source='stash^&#123;/{stash}&#125;^3' -- FILE</code>
    </li>
  </ul>
  <p>
    If git says that <code>index.lock</code> exists and no git is running there, delete that file first. If Apply then stops at
    an ignored file you do not know, git wrote it before it was stopped: move it away.
  </p>
</div>

<style>
  .unfinished { margin: 0 0 10px; padding: 6px 10px; border: 1px solid var(--intent-warning); border-radius: 4px; }
  p { margin: 4px 0; }
  ul { margin: 4px 0; padding-left: 20px; }
  code { overflow-wrap: anywhere; }
</style>
