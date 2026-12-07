/** Whether the tour is showing; started by itself once (AssistTour) or from Go to ("tour"). */
let open = $state(false);

export const assistTourControl = {
  get open() { return open; },
  start() { open = true; },
  stop() { open = false; },
};
