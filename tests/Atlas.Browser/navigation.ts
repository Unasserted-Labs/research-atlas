import { expect } from '@playwright/test';
import type { Page } from '@playwright/test';

export async function openMap(page: Page) {
  await page.getByRole('navigation', { name: 'Workspace view', exact: true }).getByRole('button', { name: 'Map', exact: true }).click();
}
export async function browseTopic(page: Page, title: string) {
  await openMap(page);
  await page.getByRole('navigation', { name: 'Research map breadcrumb', exact: true }).getByRole('button', { name: 'All research', exact: true }).click();
  await page.getByRole('button', { name: 'List view', exact: true }).click();
  await page.locator('.research-list-item').filter({ has: page.getByText(title, { exact: true }) }).click();
  await page.getByRole('button', { name: 'Graph view', exact: true }).click();
}
export async function mapActions(page: Page, title?: string) {
  if (title) await browseTopic(page, title); else await openMap(page);
  await page.getByRole('button', { name: 'Research map actions', exact: true }).click();
}
export async function createTopic(page: Page) {
  await mapActions(page);
  await page.getByRole('dialog').getByRole('button', { name: /^Add subtopic/ }).click();
}
export async function dataAction(page: Page, label: string) {
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('navigation', { name: 'Settings sections', exact: true }).getByRole('button', { name: 'Data', exact: true }).click();
  await page.getByRole('dialog').getByRole('button', { name: label, exact: true }).click();
}
export async function showMapChat(page: Page) {
  await expect(page.getByRole('button', { name: /^(Show|Hide) chat beside map$/ })).toBeVisible();
  const show = page.getByRole('button', { name: 'Show chat beside map', exact: true });
  if (await show.isVisible()) await show.click();
  await expect(page.locator('#research-chat-panel')).toBeVisible();
}
export async function agentReviews(page: Page) {
  await page.getByRole('button', { name: /^Needs review/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: /^Coding agent submissions/ }).click();
}
