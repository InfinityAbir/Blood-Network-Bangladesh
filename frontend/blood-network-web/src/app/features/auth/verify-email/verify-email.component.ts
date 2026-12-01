import { Component, OnDestroy, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { MatCardModule } from '@angular/material/card';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule } from '@angular/material/icon';
import { MatProgressSpinnerModule } from '@angular/material/progress-spinner';
import { finalize } from 'rxjs';
import { HeaderComponent } from '../../../layout/header/header.component';
import { FooterComponent } from '../../../layout/footer/footer.component';
import { AuthService } from '../../../core/services/auth.service';

@Component({
  selector: 'app-verify-email',
  standalone: true,
  imports: [CommonModule, RouterLink, FormsModule, MatCardModule, MatFormFieldModule, MatInputModule, MatButtonModule, MatIconModule, MatProgressSpinnerModule, HeaderComponent, FooterComponent],
  template: `
    <app-header />
    <main class="auth-container">
      <mat-card class="auth-card">
        <h1>Confirm your email</h1>
        <p class="hint">We sent a 6-digit code to <strong>{{ email || 'your email' }}</strong>. Enter it below to finish. It can take a minute to arrive; check the Spam folder too.</p>
        <mat-form-field appearance="outline">
          <mat-label>6-digit code</mat-label>
          <input matInput [(ngModel)]="code" inputmode="numeric" maxlength="6" autocomplete="one-time-code" (keyup.enter)="verify()" />
        </mat-form-field>
        @if (error) { <p class="error">{{ error }}</p> }
        @if (info) { <p class="ok">{{ info }}</p> }
        <div class="actions">
          <button mat-flat-button color="primary" [disabled]="loading || code.length !== 6" (click)="verify()">
            @if (loading) { <mat-spinner diameter="20" /> } @else { Confirm }
          </button>
          <button class="link-btn" [disabled]="countdown > 0 || loading" (click)="resend()">
            {{ countdown > 0 ? 'Resend code in ' + countdown + 's' : 'Resend code' }}
          </button>
          <a routerLink="/login">Back to login</a>
        </div>
      </mat-card>
    </main>
    <app-footer />
  `,
  styles: [`
    .auth-container { min-height: calc(100vh - 160px); display: flex; align-items: center; justify-content: center; padding: 32px 16px; }
    .auth-card { width: 100%; max-width: 440px; padding: 24px; border-radius: 16px; }
    h1 { margin: 0 0 8px; font-size: 1.5rem; }
    p.hint { color: var(--mat-sys-on-surface-variant, #5b4a48); margin: 0 0 16px; line-height: 1.5; }
    mat-form-field { width: 100%; }
    .actions { display: flex; flex-direction: column; gap: 8px; margin-top: 8px; }
    .error { color: #c62828; margin: 4px 0 8px; }
    .ok { color: #2e7d32; margin: 4px 0 8px; }
    .link-btn { background: none; border: none; color: #c62828; cursor: pointer; font-weight: 500; padding: 8px 0; }
    .link-btn[disabled] { color: #9e9e9e; cursor: default; }
  `]
})
export class VerifyEmailComponent implements OnDestroy {
  private auth = inject(AuthService);
  private router = inject(Router);
  phone = '';
  email = '';
  code = '';
  loading = false;
  error = '';
  info = '';
  countdown = 60;
  private timer?: ReturnType<typeof setInterval>;

  constructor() {
    const q = inject(ActivatedRoute).snapshot.queryParamMap;
    this.phone = q.get('phone') ?? '';
    this.email = q.get('email') ?? '';
    if (!this.phone) this.router.navigate(['/login']);
    this.startCountdown();
  }

  private startCountdown(): void {
    this.countdown = 60;
    clearInterval(this.timer);
    this.timer = setInterval(() => { if (this.countdown > 0) this.countdown--; else clearInterval(this.timer); }, 1000);
  }

  verify(): void {
    if (this.code.length !== 6) return;
    this.loading = true; this.error = ''; this.info = '';
    this.auth.verifyEmail(this.phone, this.code).pipe(finalize(() => this.loading = false)).subscribe({
      next: () => this.router.navigate([this.auth.getDashboardRoute()]),
      error: (err) => this.error = err.error?.message || 'That code didn\'t work. Please try again.',
    });
  }

  resend(): void {
    this.loading = true; this.error = ''; this.info = '';
    this.auth.resendVerification(this.phone).pipe(finalize(() => this.loading = false)).subscribe({
      next: (res) => { this.info = 'A new code is on its way.'; if (res.email) this.email = res.email; this.startCountdown(); },
      error: (err) => this.error = err.error?.message || 'Couldn\'t send a new code.',
    });
  }

  ngOnDestroy(): void { clearInterval(this.timer); }
}
