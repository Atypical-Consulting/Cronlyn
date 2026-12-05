// ESLint (npm run lint:js): the hand-written JavaScript of the site, the dashboard and the demo.
import js from '@eslint/js';
import globals from 'globals';

export default [
  {
    // .nuget: the package cache CI keeps in the workspace (NUGET_PACKAGES), full of third-party bundles.
    ignores: ['.claude/**', '.nuget/**', '**/node_modules/**', '**/bin/**', '**/obj/**', '_site/**', 'site/vendor/**', '**/*.min.js'],
  },
  js.configs.recommended,
  {
    // Browser scripts, loaded with a plain <script> tag (no bundler, no modules).
    files: ['site/js/**/*.js', 'src/Cronlyn.Dashboard/wwwroot/**/*.js', 'samples/Cronlyn.Demo/wwwroot/**/*.js'],
    languageOptions: {
      sourceType: 'script',
      globals: { ...globals.browser },
    },
  },
  {
    // Build scripts and checks of the site and the brand, run by Node.
    files: ['site/**/*.mjs', 'brand/**/*.mjs'],
    languageOptions: {
      sourceType: 'module',
      globals: { ...globals.node },
    },
  },
  {
    files: ['**/*.{js,mjs}'],
    linterOptions: { reportUnusedDisableDirectives: 'error' },
    rules: {
      eqeqeq: ['error', 'always', { null: 'ignore' }],
      'no-implicit-globals': 'error',
    },
  },
];
