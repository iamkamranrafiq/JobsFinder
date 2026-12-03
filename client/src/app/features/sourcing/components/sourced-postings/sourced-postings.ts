import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnDestroy,
  OnInit,
  inject,
  input,
  output,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCardModule } from '@angular/material/card';
import { MatChipsModule } from '@angular/material/chips';
import { MatListModule } from '@angular/material/list';
import { MatProgressBarModule } from '@angular/material/progress-bar';

import { ApplyPath, JobPosting } from '../../data/posting.model';
import { SourcingStore } from '../../state/sourcing.store';
import { SourceStatusBanner } from '../source-status-banner/source-status-banner';

/**
 * "Fetch jobs" and the sourced postings (F0.2-AC1). Self-contained, so another page can host it: provide
 * SourcingStore on that page's route. With `pickable`, rows with an ATS link get a "Pick" action (F0.4).
 */
@Component({
  selector: 'app-sourced-postings',
  imports: [
    DatePipe,
    MatButtonModule,
    MatCardModule,
    MatChipsModule,
    MatListModule,
    MatProgressBarModule,
    SourceStatusBanner,
  ],
  templateUrl: './sourced-postings.html',
  styleUrl: './sourced-postings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SourcedPostings implements OnInit, OnDestroy {
  protected readonly store = inject(SourcingStore);

  /** Shows "Pick" on rows that can be applied to through an ATS link (F0.4). Off by default. */
  readonly pickable = input(false);

  /** The picked posting, shown as pressed. */
  readonly pickedId = input<string | null>(null);

  readonly picked = output<JobPosting>();

  protected readonly applyPathLabels: Record<ApplyPath, string> = {
    AtsUrl: 'ATS link',
    Email: 'Email',
    NativeApply: 'Native apply',
    Unknown: 'Unknown',
  };

  ngOnInit(): void {
    this.store.enter();
  }

  ngOnDestroy(): void {
    this.store.leave();
  }
}
