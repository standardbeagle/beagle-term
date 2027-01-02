/**
 * What "All projects" lists: the tasks, or the pieces of work by project or by goal: a UI preference, kept through the backend's `ui:pref` channel and
 * written only once the stored one has been read. A paired device keeps its own choice for as long as the page lives.
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { planAccess } from './plan-access.svelte';
import { loadUiPrefs } from './ui-prefs';

export const PLAN_GROUP_PREF_KEY = 'plan.groupBy';
export type PlanGroupBy = 'task' | 'project' | 'goal';

function createPlanGroup() {
  let chosen = $state<PlanGroupBy | null>(null);
  let stored = $state<PlanGroupBy>('task');
  let loading: Promise<boolean> | null = null;

  /** Asked again by the next page after an ask that did not come through. */
  function load(): Promise<boolean> {
    loading ??= loadUiPrefs([PLAN_GROUP_PREF_KEY], (_key, value) => {
      if (value === 'task' || value === 'project' || value === 'goal') { stored = value; flushSync(); }
    }, { signal: new AbortController().signal, label: 'plan-group' }).then((ok) => {
      if (!ok) loading = null;
      return ok;
    });
    return loading;
  }

  return {
    get by(): PlanGroupBy { return chosen ?? stored; },
    /** Called as a page that shows it mounts. */
    load() { if (planAccess.mayManage) void load(); },
    set(by: PlanGroupBy) {
      chosen = by;
      if (!planAccess.mayManage) return;
      void load().then((ok) => { if (ok && chosen === by) send('ui:pref:set', { key: PLAN_GROUP_PREF_KEY, value: by }); });
    },
    /** Test seam. */
    reset() { [chosen, stored, loading] = [null, 'task', null]; }
  };
}

export const planGroup = createPlanGroup();
