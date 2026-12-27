/** The files on this window's questions (`$lib/utils/question-files`), over the window's wire. The posts and surfaces stores send them. */
import { createQuestionFiles } from '$lib/utils/question-files';
import { hostLinks } from './host-links.svelte';
import { tryRequest } from './rpc';

export const questionFiles = createQuestionFiles(tryRequest, (q) => ({ sessionManagerId: hostLinks.routeTo(q.hostKey) ?? q.sessionManagerId }));
