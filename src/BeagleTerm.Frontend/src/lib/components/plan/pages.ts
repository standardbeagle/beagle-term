import type { Component } from 'svelte';
import AllProjects from './AllProjects.svelte';
import NextDays from './NextDays.svelte';
import ProjectPage from './ProjectPage.svelte';
import type { PlanPage } from '$lib/stores/plan-view.svelte';

/** What PlanHost gives a page. What is picked is `planView`'s. */
export interface PlanPageProps {
  /** Moves on once a minute. */
  now: number;
}

/** The planning pages (list a new one in PLAN_PAGES_HERE too): a component each, which draws itself in a PlanFrame. Loaded with PlanHost, the first time one is opened. */
export const PLAN_PAGES: Partial<Record<PlanPage, Component<PlanPageProps>>> = {
  overview: AllProjects,
  project: ProjectPage,
  days: NextDays
};
