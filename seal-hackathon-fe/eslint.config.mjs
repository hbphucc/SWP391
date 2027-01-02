import { defineConfig, globalIgnores } from "eslint/config";
import nextVitals from "eslint-config-next/core-web-vitals";
import nextTs from "eslint-config-next/typescript";

const eslintConfig = defineConfig([
  ...nextVitals,
  ...nextTs,
  {
    // No comment in a file can turn a rule off. An exception belongs here, with its reason.
    linterOptions: { noInlineConfig: true },
    rules: {
      // Avatars and event images come from the API host at any size, so next/image does not fit.
      "@next/next/no-img-element": "off",
      "no-restricted-syntax": [
        "error",
        {
          selector: "CallExpression:matches([callee.name='setTimeout'], [callee.object.name=/^(window|globalThis)$/][callee.property.name='setTimeout']):matches([arguments.length=1], [arguments.1.value=0])",
          message: "A timer without a delay hides an ordering problem. Set the state while rendering, or use useHydrated.",
        },
      ],
    },
  },
  // Override default ignores of eslint-config-next.
  globalIgnores([
    // Default ignores of eslint-config-next:
    ".next/**",
    "out/**",
    "build/**",
    "next-env.d.ts",
    "playwright-report/**",
    "test-results/**",
  ]),
]);

export default eslintConfig;
