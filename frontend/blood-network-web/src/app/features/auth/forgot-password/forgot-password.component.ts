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
  selector: 'app-forgot-password',
  standalone: true,
  imports: [CommonModule, RouterLink, FormsModule, MatCardModule, MatFormFieldModule, MatInputModule, MatButtonModule, MatIconModule, MatProgressSpinnerModule, HeaderComponent, FooterComponent],
  template: `
    <app-header />
    <main class="auth-container">
      <mat-card class="auth-card">
        <h1>Reset password</h1>
        @if (step === 1) {
          <p class="hint">Enter your account's phone number or email so we can find it. The code goes to the email address on your account, not by SMS.</p>
          <mat-form-field appearance="outline">
            <mat-label>Account phone number or email</mat-label>
            <input matInput [(ngModel)]="identifier" (keyup.enter)="send()" />
          </mat-form-field>
          @if (error) { <p class="error">{{ error }}</p> }
          <div class="actions">
            <button mat-flat-button color="primary" [disabled]="loading || !identifier.trim()" (click)="send()">
              @if (loading) { <mat-spinner diameter="20" /> } @else { Email me a code }
            </button>
            <a routerLink="/login">Back to login</a>
          </div>
        } @else if (step === 2) {
          <p class="hint">We sent a code to <strong>{{ email }}</strong>.</p>
          <mat-form-field appearance="outline">
            <mat-label>6-digit code</mat-label>
            <input matInput [(ngModel)]="code" inputmode="numeric" maxlength="6" autocomplete="one-time-code" />
          </mat-form-field>
          <mat-form-field appearance="outline">
            <mat-label>New password</mat-label>
            <input matInput [(ngModel)]="password" type="password" autocomplete="new-password" />
            <mat-hint>At least 8 characters with upper & lower case letters and a number</mat-hint>
          </mat-form-field>
          <mat-form-field appearance="outline">
            <mat-label>Confirm new password</mat-label>
            <input matInput [(ngModel)]="confirm" type="password" autocomplete="new-password" (keyup.enter)="reset()" />
          </mat-form-field>
          @if (error) { <p class="error">{{ error }}</p> }
          <div class="actions">
            <button mat-flat-button color="primary" [disabled]="loading" (click)="reset()">
              @if (loading) { <mat-spinner diameter="20" /> } @else { Set new password }
            </button>
            <button class="link-btn" [disabled]="loading" (click)="send()">Resend code</button>
          </div>
        } @else {
          <p class="ok">✓ Password updated. You can now log in with your new password.</p>
          <div class="actions"><a mat-flat-button color="primary" routerLink="/login">Back to login</a></div>
        }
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
export class ForgotPasswordComponent implements OnDestroy {
  private auth = inject(AuthService);
  step = 1;
  identifier = '';
  email = '';
  code = '';
  password = '';
  confirm = '';
  loading = false;
  error = '';

  send(): void {
    if (!this.identifier.trim()) return;
    this.loading = true; this.error = '';
    this.auth.forgotPassword(this.identifier.trim()).pipe(finalize(() => this.loading = false)).subscribe({
      next: (res) => { this.email = res.email ?? ''; this.step = 2; },
      error: (err) => this.error = err.error?.message || 'Couldn\'t send the code.',
    });
  }

  reset(): void {
    this.error = '';
    if (this.code.length !== 6) { this.error = 'Enter the 6-digit code from the email.'; return; }
    if (!/^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).{8,}$/.test(this.password)) { this.error = 'Password needs at least 8 characters with upper & lower case letters and a number.'; return; }
    if (this.password !== this.confirm) { this.error = 'Passwords do not match.'; return; }
    this.loading = true;
    this.auth.resetPassword(this.identifier.trim(), this.code, this.password).pipe(finalize(() => this.loading = false)).subscribe({
      next: () => this.step = 3,
      error: (err) => this.error = err.error?.message || 'Couldn\'t reset the password.',
    });
  }

  ngOnDestroy(): void {}
}
