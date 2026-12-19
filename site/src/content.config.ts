import { defineCollection } from 'astro:content';
import { docsLoader } from '@astrojs/starlight/loaders';
import { docsSchema } from '@astrojs/starlight/schema';
import { repoDocsLoader, unionLoader, DEV_DOCS_PREFIX } from './loaders/repo-docs';

// One `docs` collection, two sources:
//  - src/content/docs/**: the user guide (`guide/…`) and any page written for the site itself;
//  - the repository's `docs/` folder: the developer docs, published under `docs/…`. They stay in the repo
//    root because the code, tests and AGENTS.md link to them there (and one test reads a schema from it).
export const collections = {
  docs: defineCollection({
    loader: unionLoader([
      { loader: docsLoader(), owns: (id) => id !== DEV_DOCS_PREFIX && !id.startsWith(`${DEV_DOCS_PREFIX}/`) },
      { loader: repoDocsLoader(), owns: (id) => id === DEV_DOCS_PREFIX || id.startsWith(`${DEV_DOCS_PREFIX}/`) },
    ]),
    schema: docsSchema(),
  }),
};
