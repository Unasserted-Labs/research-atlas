import { test, expect } from '@playwright/test';

test('the browser handoff opens ChatGPT settings without initiating a login or changing providers', async ({ page }) => {
  const changes: string[] = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().includes('/api/provider/')) changes.push(request.url());
  });
  await page.goto('/?connect=chatgpt');
  await expect(page.getByRole('button', { name: 'Sign in with ChatGPT' })).toBeVisible();
  await expect(page.getByLabel('Model provider')).toHaveValue('chatgpt');
  await expect(page).toHaveURL('http://127.0.0.1:5173/');
  expect(changes).toEqual([]);
});
