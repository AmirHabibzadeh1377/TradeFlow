import {defineConfig} from '@playwright/test';
export default defineConfig({
  testDir:'e2e', workers:1, timeout:60000, expect:{timeout:12000},
  use:{channel:'chrome', screenshot:'only-on-failure', viewport:{width:1440,height:940}}
});
