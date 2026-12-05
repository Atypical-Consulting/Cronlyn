// Stylelint (npm run lint:css): the hand-written CSS of the site, the dashboard and the demo.
export default {
  extends: ['stylelint-config-standard'],
  // Generated: tokens.css and daisyui-theme.css by brand/build.mjs from brand/tokens.json (the dashboard keeps a copy), css/ by the
  // DaisyBlazor Tailwind build. Fix the generator, not the output.
  ignoreFiles: ['**/tokens.css', '**/daisyui-theme.css', 'src/Cronlyn.Dashboard/wwwroot/css/**', '**/node_modules/**', '**/bin/**', '**/obj/**', '_site/**', 'site/vendor/**'],
  rules: {
    // Class names are BEM: block, block__element, block--modifier.
    'selector-class-pattern': [
      '^[a-z][a-z0-9]*(-[a-z0-9]+)*(__[a-z0-9]+(-[a-z0-9]+)*)?(--[a-z0-9]+(-[a-z0-9]+)*)?$',
      { message: 'Expected a BEM class name (block, block__element, block--modifier)' },
    ],
    // The stylesheets are ordered by component, and each component keeps its states and breakpoints next to it. The rule compares
    // unrelated selectors across components (".tool:hover" against ".log li") and would force that order apart.
    'no-descending-specificity': null,
    // Related one-line rules sit together without blank lines; a comment and a blank line separate sections.
    'rule-empty-line-before': null,
    'at-rule-empty-line-before': null,
    'comment-empty-line-before': null,
    'declaration-empty-line-before': null,
    'custom-property-empty-line-before': null,
    // The house spellings: currentColor, (max-width: 860px) and url(...) without quotes.
    'value-keyword-case': ['lower', { ignoreKeywords: ['currentColor'] }],
    'media-feature-range-notation': 'prefix',
    'function-url-quotes': 'never',
    // iOS Safari reads only the prefixed -webkit-text-size-adjust.
    'property-no-vendor-prefix': [true, { ignoreProperties: ['-webkit-text-size-adjust'] }],
  },
};
