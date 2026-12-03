import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnDestroy,
  OnInit,
  inject,
  signal,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCardModule } from '@angular/material/card';
import { MatChipsModule } from '@angular/material/chips';
import { MatListModule } from '@angular/material/list';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { RouterLink } from '@angular/router';

import { SourcedPostings } from '../../../sourcing/components/sourced-postings/sourced-postings';
import { CyclesApi } from '../../data/cycles.api';
import { FIELD_REASON_TEXTS, STAGE_LABELS, STATUS_LABELS } from '../../data/cycle.model';
import { CycleStore } from '../../state/cycle.store';

/** F0.4: upload a CV, fetch jobs, pick one, run a DryRun cycle and see its outcome with the screenshot. */
@Component({
  selector: 'app-dry-run',
  imports: [
    DatePipe,
    RouterLink,
    MatButtonModule,
    MatCardModule,
    MatChipsModule,
    MatListModule,
    MatProgressBarModule,
    SourcedPostings,
  ],
  templateUrl: './dry-run.html',
  styleUrl: './dry-run.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DryRun implements OnInit, OnDestroy {
  protected readonly store = inject(CycleStore);
  private readonly api = inject(CyclesApi);

  protected readonly selectedFile = signal<File | null>(null);
  protected readonly statusLabels = STATUS_LABELS;
  protected readonly stageLabels = STAGE_LABELS;
  protected readonly fieldReasons = FIELD_REASON_TEXTS;

  ngOnInit(): void {
    this.store.enter();
  }

  ngOnDestroy(): void {
    this.store.leave();
  }

  protected onFileChange(input: HTMLInputElement): void {
    this.selectedFile.set(input.files?.item(0) ?? null);
  }

  protected onUpload(): void {
    const file = this.selectedFile();
    if (file) {
      this.store.uploadCv(file);
    }
  }

  protected screenshotUrl(id: string, step: number): string {
    return this.api.screenshotUrl(id, step);
  }
}
