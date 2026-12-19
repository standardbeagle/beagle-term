<!--
  The plain-English list of what usage statistics contain and never contain, shared by the
  first-run card and Settings so the two can never say different things. The exact field list is
  docs/privacy/telemetry.md; this is its summary, and the preview beside it is the real thing.
-->
<div class="fields">
  <div>
    <h3>What is sent, once a day</h3>
    <ul data-testid="telemetry-sent-list">
      <li>The BeagleTerm version, how it was installed, the OS family and major version, and the processor type</li>
      <li>How many local, WSL and SSH sessions were opened, as a range (such as “2-4”)</li>
      <li>Which agents, widgets and panels were opened, as ranges</li>
      <li>Startup and connect times, as ranges (such as “1-2s”)</li>
      <li>Error types and the names of the BeagleTerm functions they happened in</li>
    </ul>
  </div>
  <div>
    <h3>Never sent</h3>
    <ul data-testid="telemetry-never-list">
      <li>Commands, terminal output, prompts or anything an agent wrote</li>
      <li>File names, folders or paths, repository names</li>
      <li>Host names, user names, environment values, error messages</li>
      <li>Your IP address: the collector drops it (Cloudflare, which carries the request, sees it in transit)</li>
    </ul>
  </div>
</div>

<style>
  .fields { display: grid; gap: 4px; }
  h3 { margin: 6px 0 2px; font-size: 0.9em; font-weight: 600; }
  ul { margin: 0; padding-left: 18px; font-size: 0.88em; }
  li { margin: 1px 0; }
</style>
