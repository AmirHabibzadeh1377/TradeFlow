import {defineConfig} from '@playwright/test';
export default defineConfig({
  testDir:'e2e', workers:1, timeout:60000, expect:{timeout:12000},
  use:{channel:process.env.TF_BROWSER || (process.platform === 'win32' ? 'chrome' : undefined), screenshot:'only-on-failure', viewport:{width:1440,height:940}}
});
