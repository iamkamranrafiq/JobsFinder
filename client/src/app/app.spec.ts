import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';

import { App } from './app';
import { SESSION_STORAGE_KEY } from './core/auth/auth.model';

@Component({ template: '' })
class Blank {}

function signIn(): void {
  localStorage.setItem(
    SESSION_STORAGE_KEY,
    JSON.stringify({
      accessToken: 't',
      expiresAt: new Date(Date.now() + 60_000).toISOString(),
      user: { id: 'u', tenantId: 't', email: 'ada@example.com' },
    }),
  );
}

describe('App', () => {
  beforeEach(() => {
    localStorage.clear();
    signIn();
  });

  it('renders the brand link', async () => {
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    expect(
      (fixture.nativeElement as HTMLElement).querySelector('.topbar a')?.textContent,
    ).toContain('JobsFinder');
  });

  it('D4-AC3 renders a Material toolbar with the product name and CV/Jobs/DryRun navigation', async () => {
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;

    const toolbar = el.querySelector('mat-toolbar');
    expect(toolbar).not.toBeNull();
    expect(toolbar?.querySelector('.brand')?.textContent?.trim()).toBe('JobsFinder');
    const links = [...el.querySelectorAll<HTMLAnchorElement>('nav[aria-label="Main"] a')];
    expect(links.map((a) => [a.textContent?.trim(), a.getAttribute('href')])).toEqual([
      ['CV', '/cv'],
      ['Jobs', '/jobs'],
      ['DryRun', '/dry-run'],
    ]);
    expect(el.querySelector('main.container router-outlet')).not.toBeNull();
  });

  it('D4-AC3 highlights the active route', async () => {
    TestBed.configureTestingModule({
      imports: [App],
      providers: [
        provideRouter([
          { path: 'cv', component: Blank },
          { path: 'jobs', component: Blank },
        ]),
      ],
    });
    const fixture = TestBed.createComponent(App);
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl('/jobs');
    fixture.detectChanges();
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    const jobs = el.querySelector<HTMLAnchorElement>('nav a[href="/jobs"]')!;
    const cv = el.querySelector<HTMLAnchorElement>('nav a[href="/cv"]')!;

    expect(jobs.classList).toContain('active');
    expect(jobs.getAttribute('aria-current')).toBe('page');
    expect(cv.classList).not.toContain('active');
    expect(cv.getAttribute('aria-current')).toBeNull();
  });

  it('F1.1-AC1 shows who is signed in and a Sign out button', async () => {
    await TestBed.configureTestingModule({ imports: [App], providers: [provideRouter([])] }).compileComponents();
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;

    expect(el.querySelector('[data-testid="signed-in-email"]')?.textContent).toContain('ada@example.com');
    expect([...el.querySelectorAll('button')].map((b) => b.textContent?.trim())).toContain('Sign out');
  });

  it('F1.1-BR5 signed out, shows Sign in and Create account instead of the feature navigation', async () => {
    localStorage.clear();
    await TestBed.configureTestingModule({ imports: [App], providers: [provideRouter([])] }).compileComponents();
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;

    expect(el.querySelector('nav[aria-label="Main"]')).toBeNull();
    const links = [...el.querySelectorAll<HTMLAnchorElement>('.account a')];
    expect(links.map((a) => [a.textContent?.trim(), a.getAttribute('href')])).toEqual([
      ['Sign in', '/login'],
      ['Create account', '/register'],
    ]);
  });
});
