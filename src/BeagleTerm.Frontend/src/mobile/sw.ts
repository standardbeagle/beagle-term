/**
 * The phone's service worker (`/m/sw.js`, scope `/m/`): shows Web Push notifications and routes their taps
 * (DESIGN.md "Push (W6)"). Everything it does is in `push-notify.ts`, which vitest drives with a fake scope.
 */
import { installServiceWorker, type WorkerScopeLike } from './push-notify';

installServiceWorker(self as unknown as WorkerScopeLike);
