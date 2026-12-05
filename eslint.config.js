// ESLint (npm run lint:js): the hand-written JavaScript of the site, the dashboard and the demo.
import js from '@eslint/js';
import globals from 'globals';

export default [
  {
    // .nuget: the package cache CI keeps in the workspace (NUGET_PACKAGES), full of third-party bundles.
    ignores: ['.claude/**', '.nuget/**', '**/node_modules/**', '**/bin/**', '**/obj/**', '_site/**', 'site/vendor/**', 'src/Cronlyn.Dashboard/wwwroot/vendor/**', '**/*.min.js'],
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
    // The dashboard's collocated component scripts (Component.razor.js), loaded with <script type="module"> next to blazor.web.js.
    files: ['src/Cronlyn.Dashboard/Components/**/*.razor.js'],
    languageOptions: {
      sourceType: 'module',
      globals: { ...globals.browser, Blazor: 'readonly' },
    },
  },
  {
    // The factory floor's ES modules (QueuesScene.razor imports scene.js, which imports the layout and the vendored three.js).
    files: ['src/Cronlyn.Dashboard/wwwroot/scene/*.js'],
    languageOptions: {
      sourceType: 'module',
      globals: { ...globals.browser },
    },
  },
  {
    // Build scripts and checks of the site and the brand, and the dashboard's script checks (tests/js), run by Node.
    files: ['site/**/*.mjs', 'brand/**/*.mjs', 'tests/js/*.mjs'],
    languageOptions: {
      sourceType: 'module',
      globals: { ...globals.node },
    },
  },
  {
    // The scripts of NodeJobs.feature, the E2E tests and the NativeAOT sample, run as jobs by Node.
    files: ['tests/**/Fixtures/**/*.mjs', 'tests/Cronlyn.AotSample/*.mjs'],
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
