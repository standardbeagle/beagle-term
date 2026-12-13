// The brand in one place. The site title, landing page, JSON-LD and social links read these.
//
// Visual swap points: the logo and icon files are the repository's own (assets/icon/, the green-glow
// Standard Beagle mark), referenced by path and never copied, so a new mark there is picked up by the next
// build. The colours are the variables in src/brand/brand.css. The social preview image is public/og/beagle-term.png,
// rendered from src/brand/social-card.svg (both from the brand PR, #250).
export const brand = {
  name: 'BeagleTerm',
  description:
    'A desktop terminal whose sessions outlive the window: persistent shells, WSL and SSH remoting, live interactive output, cross-platform bash, and built-in coding agents.',
  repoUrl: 'https://github.com/standardbeagle/beagle-term',
  releasesUrl: 'https://github.com/standardbeagle/beagle-term-releases/releases',
  org: {
    name: 'Standard Beagle',
    url: 'https://standardbeagle.com',
    hub: 'https://dev.standardbeagle.com/',
    github: 'https://github.com/standardbeagle',
  },
  /** Paths relative to the site root (site/). */
  assets: {
    /** The docs header's logo slot (Starlight) and the landing page's header: the mark drawn for ~64 px. */
    logo: '../assets/icon/beagle-term-mid.svg',
    /** The landing page's large mark and the social preview's. */
    mark: '../assets/icon/beagle-term.svg',
    /** Browser tab icon: the variant drawn on the 16 px grid. Served as /favicon.svg. */
    favicon: '../assets/icon/beagle-term-tiny.svg',
    /** The Standard Beagle wordmark lockup, for dark and light backgrounds. */
    lockup: '../assets/icon/sb-lockup.svg',
    lockupLight: '../assets/icon/sb-lockup-light.svg',
    /** Raster mark for JSON-LD's Organization.logo, which must be a bitmap. Served as /og/standard-beagle-logo.png. */
    logoPng: '../assets/icon/beagle-term-512.png',
    /** iOS home-screen icon (180 px), the one the phone web app uses. Served as /apple-touch-icon.png. */
    appleTouch: '../src/BeagleTerm.Frontend/public/m/apple-touch-icon.png',
  },
};
