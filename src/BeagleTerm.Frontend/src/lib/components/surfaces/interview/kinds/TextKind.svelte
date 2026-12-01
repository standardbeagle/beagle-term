<script lang="ts">
  /** text: the user's own words. */
  import type { Draft, InterviewQuestion } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();
</script>

<textarea rows={question.multiline === false ? 1 : 3} placeholder={question.placeholder || 'Your answer'}
  aria-label={question.title} disabled={locked} value={draft.text ?? ''}
  oninput={(e) => { draft.text = e.currentTarget.value; delete draft.delegated; }}></textarea>

<style>
  textarea {
    margin-top: 8px;
  }
</style>
