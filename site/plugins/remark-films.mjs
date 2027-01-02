// Plays a film on a page. The page says `![What the film shows](film:<name>)` on a line of its own, and gets a player
// for public/films/<name>/ (scripts/fetch-films.mjs) that loads only the poster and the film's length until it is started.
// A film that is not in the pinned commit fails the build: a page never shows an empty player.
import { existsSync } from 'node:fs';
import { join } from 'node:path';

const FILM = /^film:([a-z0-9][a-z0-9-]*)$/;

const element = (tagName, properties, children = []) => ({ type: 'element', tagName, properties, children });

/**
 * The addresses of a film's files; throws when one is not in the pinned commit. The landing page's player uses it too.
 * @param {{ filmsDir: string, base: string }} options
 * @param {string} name
 */
export function filmFiles({ filmsDir, base }, name) {
  const at = (file) => {
    if (!existsSync(join(filmsDir, name, file))) throw new Error(`The film "${name}" has no ${file} in the pinned films (films.json)`);
    return `${base.replace(/\/$/, '')}/films/${name}/${file}`;
  };
  return { mp4: at(`${name}.mp4`), webm: at(`${name}.webm`), poster: at(`${name}-poster.webp`), captions: at(`${name}.vtt`) };
}

/** @param {{ filmsDir: string, base: string }} options */
export default function remarkFilms(options) {
  const player = (name, title, vfile, node) => {
    let files;
    try {
      files = filmFiles(options, name);
    } catch (e) {
      vfile.fail(e.message, node);
    }
    if (!title) vfile.fail(`The film "${name}" needs a text that says what it shows`, node);
    return element(
      'video',
      // Not preload 'none': Chromium then ignores a click on the picture, and only the small play button starts the film.
      { controls: true, preload: 'metadata', playsInline: true, poster: files.poster, width: 1920, height: 1080, ariaLabel: title },
      [
        // A browser takes the first one it can play: the MP4 nearly everywhere, the WebM where there is no H.264.
        element('source', { src: files.mp4, type: 'video/mp4' }),
        element('source', { src: files.webm, type: 'video/webm' }),
        // Not on by itself: the films carry their captions in the picture.
        element('track', { kind: 'captions', src: files.captions, srcLang: 'en', label: 'English' }),
      ],
    );
  };

  const visit = (parent, vfile) => {
    parent.children.forEach((node, i) => {
      if (node.type === 'image' && node.url.startsWith('film:')) vfile.fail('A film stands on a line of its own', node);
      const only = node.type === 'paragraph' && node.children.length === 1 ? node.children[0] : undefined;
      if (only?.type === 'image' && only.url.startsWith('film:')) {
        const name = only.url.match(FILM)?.[1];
        if (!name) vfile.fail(`"${only.url}" is not the name of a film`, node);
        parent.children[i] = {
          type: 'paragraph',
          children: [],
          data: { hName: 'figure', hProperties: { className: ['film'] }, hChildren: [player(name, only.alt?.trim(), vfile, node)] },
        };
      } else if (node.children) visit(node, vfile);
    });
  };
  return (tree, vfile) => visit(tree, vfile);
}
