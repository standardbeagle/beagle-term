<script lang="ts">
  /** git was cut off while it changed files. BeagleTerm only says so: what is on disk can be the user's own work. */
  import { count, type Unfinished } from './git-history';

  let { unfinished }: { unfinished: Unfinished } = $props();
  const more = $derived(unfinished.fileCount - unfinished.files.length);
</script>

<div class="unfinished" role="status">
  <p>
    <strong>git was stopped while it changed files on disk.</strong>
    {unfinished.branch} still has its earlier commits, and the restore point <code>{unfinished.restorePoint}</code> keeps them too.
    But {count(unfinished.fileCount, 'file is', 'files are')} not as {unfinished.branch} has {unfinished.fileCount === 1 ? 'it' : 'them'}:
    {unfinished.files.join(', ')}{more > 0 ? ` and ${count(more, 'more file')}` : ''}.
  </p>
  <p>BeagleTerm leaves them alone, because your own changes can be among them. In a terminal:</p>
  <ul>
    <li><code>git status</code> shows what is there.</li>
    <li>
      <code>git stash push --include-untracked</code> puts everything that is not committed aside, your own changes too. The
      folder then matches {unfinished.branch} again, and you can apply again.
    </li>
    <li><code>git restore --source='stash@&#123;0&#125;' -- FILE</code> takes one file with your own changes back out.</li>
  </ul>
  <p>If git says that <code>index.lock</code> exists and no git is running there, delete that file first.</p>
</div>

<style>
  .unfinished { margin: 0 0 10px; padding: 6px 10px; border: 1px solid var(--intent-warning); border-radius: 4px; }
  p { margin: 4px 0; }
  ul { margin: 4px 0; padding-left: 20px; }
  code { overflow-wrap: anywhere; }
</style>
