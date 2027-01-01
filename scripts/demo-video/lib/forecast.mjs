// The invented key of the secrets films, and the stand-in script that only answers to it.
import {stackSh} from './stack.mjs';

export const NAME = 'WEATHER_API_KEY', KEY = 'demo-7Qm2-invented-4417';
const SCRIPT = `// a stand-in for a weather service: it only answers to the demo key
const key = process.env.${NAME};
if (!key) { console.error('${NAME} is not set'); process.exit(1); }
if (key !== '${KEY}') { console.error('401: unknown key'); process.exit(1); }
console.log('Tomorrow in Chicago: snow, -4 to 1 °C');
`;
export const writeForecast = () => stackSh(`cat > ~/beagle-demo/forecast.mjs <<'EOS'\n${SCRIPT}EOS`);
