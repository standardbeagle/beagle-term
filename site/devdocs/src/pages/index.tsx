import type {ReactNode} from 'react';
import Link from '@docusaurus/Link';
import Layout from '@theme/Layout';
import styles from './index.module.css';

// The project's home page, https://dev.standardbeagle.com/beagle-term/ — the repository's homepage URL.
// The docs plugin serves under /docs (routeBasePath), so without this page the site root had no route
// and GitHub Pages answered 404 for it. Keep it a signpost: install steps live in the user guide
// (site/guide), which changes with each release, so this page links there rather than repeating them.

const GUIDE = 'https://dev.standardbeagle.com/beagle-term/guide/';

const paths: {title: string; href: string; text: string; external?: boolean}[] = [
  {
    title: 'Install BeagleTerm',
    href: `${GUIDE}install/`,
    text: 'Windows installer, Linux and macOS archives, the agent plugin and the phone web host.',
    external: true,
  },
  {
    title: 'User guide',
    href: GUIDE,
    text: 'Your first session, persistent sessions, WSL and SSH remoting, the dock and the coding agents.',
    external: true,
  },
  {
    title: 'Developer documentation',
    href: '/docs/',
    text: 'Architecture, the session server, the PowerShell integration and the API reference.',
  },
  {
    title: 'Source on GitHub',
    href: 'https://github.com/standardbeagle/beagle-term',
    text: 'Code, issues and releases. Apache-2.0.',
    external: true,
  },
];

export default function Home(): ReactNode {
  return (
    <Layout
      title="A desktop terminal with persistent sessions"
      description="BeagleTerm is a desktop terminal whose sessions live on a server process: shells, commands and agent chats survive closing the window, locally and on WSL and SSH hosts.">
      <header className={styles.hero}>
        <div className="container">
          <h1 className={styles.title}>BeagleTerm</h1>
          <p className={styles.lead}>
            A desktop terminal whose sessions live on a server process, not in the window. Close the
            window and your shells, running commands and agent chats are still there when you open it
            again — on this machine, and on the WSL and SSH hosts BeagleTerm deploys its session server to.
          </p>
          <div className={styles.buttons}>
            <Link className="button button--primary button--lg" href={`${GUIDE}install/`}>
              Install
            </Link>
            <Link className="button button--secondary button--lg" to="/docs/">
              Read the docs
            </Link>
          </div>
        </div>
      </header>
      <main className="container margin-vert--xl">
        <h2 className="text--center margin-bottom--lg">Where to go next</h2>
        <div className="row">
          {paths.map((p) => (
            <div key={p.title} className="col col--3 margin-bottom--lg">
              <Link
                className={styles.card}
                {...(p.external ? {href: p.href} : {to: p.href})}>
                <h3>{p.title}</h3>
                <p>{p.text}</p>
              </Link>
            </div>
          ))}
        </div>
      </main>
    </Layout>
  );
}
