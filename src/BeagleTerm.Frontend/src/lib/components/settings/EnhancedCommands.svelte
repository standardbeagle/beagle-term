<!--
  Enhanced commands (docs/features/enhanced-commands.md): what Enter does with a line that has an enhanced view, the
  built-in rules with a choice each, and the user's own. The session server reads the rules and says what is wrong with
  them; this page edits the stored text and shows its answer.
-->
<script lang="ts">
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';
  import RadioList from './kit/RadioList.svelte';
  import CollectionEditor from './kit/CollectionEditor.svelte';
  import Field from './kit/Field.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import {
    fetchEnhancedRules, hasOneRule, nextRuleId, withChoice, withEnter, withRule, withoutRule,
    type EnhancedChoice, type EnhancedRuleInfo, type EnhancedRulesInfo, type UserRule,
  } from '$lib/stores/enhanced-commands';

  interface Draft { match: string; does: 'view' | 'run' | 'standard'; view: string; run: string }

  const otherKey = keybindingsStore.getKeysForAction('command:alternate');
  const stored = $derived(settingsStore.enhancedCommands);
  let info = $state.raw<EnhancedRulesInfo | null>(null);
  let failed = $state<string | null>(null);
  let confirmReset = $state(false);

  $effect(() => {
    const text = stored;
    let current = true;
    void fetchEnhancedRules(undefined, text).then((answer) => {
      if (!current) return;
      if ('error' in answer) failed = answer.error;
      else { info = answer.info; failed = null; }
    });
    return () => { current = false; };
  });

  const editable = $derived(!!info?.readable);
  const builtIns = $derived(info?.rules.filter((r) => r.builtIn) ?? []);
  const own = $derived(info?.rules.filter((r) => !r.builtIn) ?? []);
  const set = (text: string | null) => settingsStore.setEnhancedCommands(text);

  const word = (enter: 'enhanced' | 'standard') => (enter === 'enhanced' ? 'Enhanced' : 'Standard');
  const choices = $derived([
    { value: 'default' as const, label: 'Default', description: `Follows the setting above (${word(info?.enter ?? 'enhanced')})` },
    { value: 'enhanced' as const, label: 'Enhanced', description: `Enter opens the enhanced view, ${otherKey} runs the standard command` },
    { value: 'standard' as const, label: 'Standard', description: `Enter runs the standard command, ${otherKey} opens the enhanced view` },
    { value: 'off' as const, label: 'Off', description: 'The rule is not used' },
  ]);

  const does = (rule: EnhancedRuleInfo) =>
    rule.standard ? 'Keeps the standard command' : rule.view ? `Opens ${rule.title}` : `Runs ${rule.run}`;

  const createDraft = (): Draft => ({ match: '', does: 'view', view: info?.views[0]?.id ?? '', run: '' });
  const editDraft = (rule: EnhancedRuleInfo): Draft => ({
    match: rule.match.join(' '), does: rule.standard ? 'standard' : rule.view ? 'view' : 'run',
    view: rule.view ?? info?.views[0]?.id ?? '', run: rule.run ?? '',
  });

  function validate(draft: Draft, { submitted }: { submitted: boolean }) {
    const errors: Record<string, string> = {};
    if (submitted && !draft.match.trim()) errors.match = 'Enter the command to match.';
    if (submitted && draft.does === 'run' && !draft.run.trim()) errors.run = 'Enter the command to run.';
    return errors;
  }

  /** The server reads the rule before it is stored: a rule it would leave out is refused here, in its words. */
  async function save(draft: Draft, _mode: 'create' | 'edit', item: EnhancedRuleInfo | null): Promise<string | null> {
    const id = item?.id ?? nextRuleId([...(info?.rules.map((r) => r.id) ?? []), ...(info?.problems.map((p) => p.rule ?? '') ?? [])]);
    const rule: UserRule = {
      id, match: draft.match.trim(),
      ...(draft.does === 'standard' ? { standard: true as const } : draft.does === 'view' ? { view: draft.view } : { run: draft.run.trim() }),
      ...(item?.choice ? { choice: item.choice } : {}),
    };
    const text = withRule(stored, rule);
    const answer = await fetchEnhancedRules(undefined, text);
    if ('error' in answer) return answer.error;
    const problem = answer.info.problems.find((p) => p.rule === id);
    if (problem) return problem.message;
    if (!answer.info.rules.some((r) => r.id === id)) return 'The rule could not be added: there are too many rules.';
    set(text);
    return null;
  }

  async function remove(rule: EnhancedRuleInfo): Promise<string | null> {
    set(withoutRule(stored, rule.id));
    return null;
  }
</script>

{#snippet about()}
  Some commands have a view of their own: <code>git status</code> can open the git panel. {otherKey} does what Enter does not.
  Only a command you type is affected, never a script or an agent. A line with pipes, redirects or an option the view cannot
  honour always runs the standard command.
{/snippet}

{#snippet choiceOf(rule: EnhancedRuleInfo)}
  {#if !rule.standard}
    <Segmented options={choices} value={rule.choice ?? 'default'} label="What {rule.match[0]} does"
      onChange={(v: EnhancedChoice | 'default') => set(withChoice(stored, rule, v === 'default' ? null : v))} />
  {/if}
{/snippet}

{#snippet lines(rule: EnhancedRuleInfo)}
  <div class="lines">
    <div class="match">{#each rule.match as pattern (pattern)}<code>{pattern}</code>{/each}</div>
    <div class="sk-hint">{does(rule)}</div>
  </div>
{/snippet}

<SettingGroup title="Enhanced commands">
  <SettingRow label="Enter opens" description={about} stacked modified={info?.enter === 'standard'}
    onReset={() => set(withEnter(stored, 'enhanced'))} defaultText="Enhanced view">
    {#snippet control({ labelId, describedBy })}
      <div data-testid="enhanced-commands">
        {#if editable}
          <RadioList labelledBy={labelId} {describedBy} value={info!.enter}
            onChange={(v: 'enhanced' | 'standard') => set(withEnter(stored, v))}
            options={[
              { value: 'enhanced', label: 'The enhanced view', hint: `${otherKey} runs the standard command` },
              { value: 'standard', label: 'The standard command', hint: `${otherKey} opens the enhanced view` },
            ]} />
        {/if}
        {#if failed}<div class="sk-error" role="alert">The rules could not be read: {failed}</div>{/if}
        {#if info?.problems.length}
          <ul class="problems" data-testid="enhanced-problems">
            {#each info.problems as problem, i (i)}
              <li class="sk-error">
                {#if problem.rule}<code>{problem.rule}</code> is not used.{' '}{/if}{problem.message}
                {#if problem.rule && editable && hasOneRule(stored, problem.rule)}
                  <button type="button" class="sk-btn" onclick={() => set(withoutRule(stored, problem.rule!))}>Remove it</button>
                {/if}
              </li>
            {/each}
          </ul>
        {/if}
      </div>
    {/snippet}
  </SettingRow>

  {#if info && editable}
    <SettingRow label="Built-in rules" stacked>
      {#snippet control()}
        <ul class="rules" data-testid="enhanced-built-ins">
          {#each builtIns as rule (rule.id)}
            <li data-rule={rule.id}>{@render lines(rule)}{@render choiceOf(rule)}</li>
          {/each}
        </ul>
      {/snippet}
    </SettingRow>
    <SettingRow label="Your rules" description="The most specific rule wins, so a rule of yours can keep part of a built-in one standard." stacked>
      {#snippet control()}
        <CollectionEditor items={own} getKey={(r) => r.id} noun="rule" itemLabel={(r) => r.match.join(', ')}
          empty="No rules of your own." {createDraft} {editDraft} {validate} {save} {remove}>
          {#snippet row(rule: EnhancedRuleInfo)}{@render lines(rule)}{@render choiceOf(rule)}{/snippet}
          {#snippet editor({ draft, errors })}
            <Field label="Command to match" error={errors.match}
              hint="* stands for one argument, and ... at the end for any others. An option you name must be there: git diff --stat ... takes only diffs with --stat.">
              {#snippet children({ id, describedBy, invalid })}
                <input {id} class="sk-input" aria-describedby={describedBy} aria-invalid={invalid} spellcheck="false" autocomplete="off"
                  placeholder="git status ..." bind:value={draft.match} />
              {/snippet}
            </Field>
            <Field label="What it does">
              {#snippet children({ id })}
                <select {id} class="sk-input" value={draft.does} onchange={(e) => (draft.does = e.currentTarget.value as Draft['does'])}>
                  <option value="view">Open a view</option>
                  <option value="run">Run another command</option>
                  <option value="standard">Keep the standard command</option>
                </select>
              {/snippet}
            </Field>
            {#if draft.does === 'view'}
              <Field label="View">
                {#snippet children({ id })}
                  <select {id} class="sk-input" value={draft.view} onchange={(e) => (draft.view = e.currentTarget.value)}>
                    {#each info!.views as view (view.id)}<option value={view.id}>{view.title}</option>{/each}
                  </select>
                {/snippet}
              </Field>
            {:else if draft.does === 'run'}
              <Field label="Command to run" error={errors.run} hint={'{args} is replaced by what * and ... took.'}>
                {#snippet children({ id, describedBy, invalid })}
                  <input {id} class="sk-input" aria-describedby={describedBy} aria-invalid={invalid} spellcheck="false" autocomplete="off"
                    placeholder={'lazygit {args}'} bind:value={draft.run} />
                {/snippet}
              </Field>
            {/if}
          {/snippet}
        </CollectionEditor>
      {/snippet}
    </SettingRow>
  {/if}
  {#if stored}
    <div class="reset">
      {#if confirmReset}
        <span>This removes your rules and choices.</span>
        <button type="button" class="sk-btn" onclick={() => { confirmReset = false; set(null); }}>Reset</button>
        <button type="button" class="sk-btn" onclick={() => { confirmReset = false; }}>Cancel</button>
      {:else}
        <button type="button" class="sk-btn" data-testid="enhanced-reset" onclick={() => { confirmReset = true; }}>Reset to the built-in rules…</button>
      {/if}
    </div>
  {/if}
</SettingGroup>

<style>
  .rules, .problems { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 10px; }
  .problems { margin-top: 8px; gap: 6px; }
  .rules li { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 6px 16px; }
  .lines { min-width: 0; }
  .match { display: flex; flex-wrap: wrap; gap: 4px 10px; }
  .match code { overflow-wrap: anywhere; }
  .reset { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; padding: 10px 0; }
</style>
