-- Patina · 存储架构契约 v1.9 · V001 建库建表
-- 执行账号：管理员

SET time_zone = '+00:00';

CREATE DATABASE IF NOT EXISTS tldb
  DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
USE tldb;

-- 用户（契约 5.1）：可修改，不可删除（停用代替删除）
-- role：admin 系统管理员 / user 用户 / reviewer 审阅者（只读）
CREATE TABLE app_user (
  id             INT UNSIGNED NOT NULL AUTO_INCREMENT,
  username       VARCHAR(32)  CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  display_name   VARCHAR(64)  NOT NULL,
  password_hash  VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin NULL,
  role           VARCHAR(8)   CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'user',
  is_active      TINYINT(1)   NOT NULL DEFAULT 1,
  created_at     DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  updated_at     DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  updated_by     INT UNSIGNED NULL,
  PRIMARY KEY (id),
  UNIQUE KEY uk_app_user_username (username),
  CONSTRAINT fk_app_user_updated_by FOREIGN KEY (updated_by) REFERENCES app_user (id),
  CONSTRAINT ck_app_user_username CHECK (username REGEXP '^[a-z][a-z0-9_.-]{1,31}$'),
  CONSTRAINT ck_app_user_name     CHECK (CHAR_LENGTH(TRIM(display_name)) > 0),
  CONSTRAINT ck_app_user_role     CHECK (role IN ('admin', 'user', 'reviewer')),
  CONSTRAINT ck_app_user_active   CHECK (is_active IN (0, 1))
) ENGINE = InnoDB;

-- 属性字典：商品有哪些属性（可修改，不可删除）
CREATE TABLE attribute_def (
  attr_key    VARCHAR(32)  CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  label       VARCHAR(32)  NOT NULL,
  type        VARCHAR(16)  CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  settings    JSON         NOT NULL DEFAULT '{}',
  sort_order  INT          NOT NULL DEFAULT 0,
  is_active   TINYINT(1)   NOT NULL DEFAULT 1,
  is_system   TINYINT(1)   NOT NULL DEFAULT 0,
  created_at  DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  created_by  INT UNSIGNED NOT NULL,
  updated_at  DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3) ON UPDATE CURRENT_TIMESTAMP(3),
  updated_by  INT UNSIGNED NOT NULL,
  PRIMARY KEY (attr_key),
  CONSTRAINT fk_attribute_def_created_by FOREIGN KEY (created_by) REFERENCES app_user (id),
  CONSTRAINT fk_attribute_def_updated_by FOREIGN KEY (updated_by) REFERENCES app_user (id),
  CONSTRAINT ck_attribute_def_key      CHECK (attr_key REGEXP '^[a-z][a-z0-9_]{0,31}$'),
  CONSTRAINT ck_attribute_def_type     CHECK (type IN ('text','textarea','integer','number','boolean','date','datetime','select','tags','files')),
  CONSTRAINT ck_attribute_def_flags    CHECK (is_active IN (0, 1) AND is_system IN (0, 1)),
  CONSTRAINT ck_attribute_def_settings CHECK (JSON_VALID(settings) AND JSON_TYPE(settings) = 'OBJECT')
) ENGINE = InnoDB;

-- 标签字典（契约 5.3）：名称唯一（不区分大小写）；可修改，不可删除
CREATE TABLE tag (
  id           INT UNSIGNED NOT NULL AUTO_INCREMENT,
  name         VARCHAR(64)  NOT NULL,
  group_name   VARCHAR(32)  NULL,
  color        VARCHAR(7)   CHARACTER SET ascii COLLATE ascii_bin NULL,
  description  VARCHAR(200) NULL,
  remark       VARCHAR(500) NULL,
  is_active    TINYINT(1)   NOT NULL DEFAULT 1,
  created_at   DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  created_by   INT UNSIGNED NOT NULL,
  updated_at   DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3) ON UPDATE CURRENT_TIMESTAMP(3),
  updated_by   INT UNSIGNED NOT NULL,
  PRIMARY KEY (id),
  UNIQUE KEY uk_tag_name (name),
  CONSTRAINT fk_tag_created_by FOREIGN KEY (created_by) REFERENCES app_user (id),
  CONSTRAINT fk_tag_updated_by FOREIGN KEY (updated_by) REFERENCES app_user (id),
  CONSTRAINT ck_tag_name   CHECK (CHAR_LENGTH(TRIM(name)) > 0 AND name = TRIM(name) AND name NOT LIKE '%\n%' AND name NOT LIKE '%\r%'),
  CONSTRAINT ck_tag_group  CHECK (group_name IS NULL OR CHAR_LENGTH(TRIM(group_name)) > 0),
  CONSTRAINT ck_tag_color  CHECK (color IS NULL OR color REGEXP '^#[0-9a-f]{6}$'),
  CONSTRAINT ck_tag_active CHECK (is_active IN (0, 1))
) ENGINE = InnoDB;

-- 商品的修改记录（契约 5.4，只追加）：建档行（is_create = 1）即商品
-- changes：{属性key: 新值 | null(清空)}；标签、附件为 {"add":[id...],"remove":[id...]}
-- defs：本次改到的属性在保存时的定义；标签属性另带所涉标签的快照
-- create_key：建档行为 SN，唯一 → 每个 SN 只建档一次；工单的外键指向它
CREATE TABLE item_change (
  id           BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  request_id   CHAR(36)        CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  item_code    VARCHAR(64)     CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  is_create    TINYINT(1)      NOT NULL DEFAULT 0,
  changes      JSON            NOT NULL,
  defs         JSON            NOT NULL,
  note         VARCHAR(500)    NULL,
  user_id      INT UNSIGNED    NOT NULL,
  recorded_at  DATETIME(3)     NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  create_key   VARCHAR(64)     CHARACTER SET ascii COLLATE ascii_bin
               AS (CASE WHEN is_create = 1 THEN item_code END) PERSISTENT,
  PRIMARY KEY (id),
  UNIQUE KEY uk_item_change_request   (request_id),
  UNIQUE KEY uk_item_change_create    (create_key),
  KEY        idx_item_change_item     (item_code, id),
  KEY        idx_item_change_time     (recorded_at, id),
  KEY        idx_item_change_user     (user_id),
  CONSTRAINT fk_item_change_user FOREIGN KEY (user_id) REFERENCES app_user (id),
  CONSTRAINT ck_item_change_code    CHECK (item_code REGEXP '^[A-Z0-9][A-Z0-9._/-]{0,63}$'),
  CONSTRAINT ck_item_change_create  CHECK (is_create IN (0, 1)),
  CONSTRAINT ck_item_change_changes CHECK (JSON_VALID(changes) AND JSON_TYPE(changes) = 'OBJECT'
                                           AND JSON_LENGTH(changes) > 0 AND LENGTH(changes) <= 65535),
  CONSTRAINT ck_item_change_defs    CHECK (JSON_VALID(defs) AND JSON_TYPE(defs) = 'OBJECT' AND LENGTH(defs) <= 65535)
) ENGINE = InnoDB;

-- 附件（契约 5.6，只追加）：图片和 PDF，≤ 10 MB，按 SHA-256 去重
CREATE TABLE attachment (
  id            BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  sha256        CHAR(64)        CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  file_name     VARCHAR(255)    NOT NULL,
  content_type  VARCHAR(32)     CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  size          INT UNSIGNED    NOT NULL,
  content       MEDIUMBLOB      NOT NULL,
  user_id       INT UNSIGNED    NOT NULL,
  recorded_at   DATETIME(3)     NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  PRIMARY KEY (id),
  UNIQUE KEY uk_attachment_sha256 (sha256),
  KEY        idx_attachment_user  (user_id),
  CONSTRAINT fk_attachment_user FOREIGN KEY (user_id) REFERENCES app_user (id),
  CONSTRAINT ck_attachment_sha256 CHECK (sha256 REGEXP '^[0-9a-f]{64}$'),
  CONSTRAINT ck_attachment_type   CHECK (content_type IN ('image/jpeg', 'image/png', 'image/gif', 'image/webp', 'application/pdf')),
  CONSTRAINT ck_attachment_size   CHECK (size BETWEEN 1 AND 10485760 AND LENGTH(content) = size),
  CONSTRAINT ck_attachment_name   CHECK (CHAR_LENGTH(TRIM(file_name)) > 0)
) ENGINE = InnoDB;

-- 工单事件（契约 5.5）：每行一条工单事件，同一工单共用 wo_id；工单的信息和状态从事件推导
CREATE TABLE work_order (
  id           BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  request_id   CHAR(36)        CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  wo_id        VARCHAR(36)     CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  action       VARCHAR(8)      CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  item_code    VARCHAR(64)     CHARACTER SET ascii COLLATE ascii_bin NULL,
  title        VARCHAR(100)    NULL,
  severity     VARCHAR(8)      CHARACTER SET ascii COLLATE ascii_bin NULL,
  deadline     DATE            NULL,
  summary      VARCHAR(500)    NULL,
  attachments  JSON            NULL,
  assignee_id  INT UNSIGNED    NULL,
  user_id      INT UNSIGNED    NOT NULL,
  recorded_at  DATETIME(3)     NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  create_key   VARCHAR(36)     CHARACTER SET ascii COLLATE ascii_bin
               AS (CASE WHEN action = 'create' THEN wo_id END) PERSISTENT,
  close_key    VARCHAR(36)     CHARACTER SET ascii COLLATE ascii_bin
               AS (CASE WHEN action = 'close' THEN wo_id END) PERSISTENT,
  PRIMARY KEY (id),
  UNIQUE KEY uk_work_order_request (request_id),
  UNIQUE KEY uk_work_order_create  (create_key),
  UNIQUE KEY uk_work_order_close   (close_key),
  KEY        idx_work_order_wo     (wo_id, id),
  KEY        idx_work_order_item   (item_code),
  KEY        idx_work_order_time   (recorded_at, id),
  KEY        idx_work_order_user   (user_id),
  KEY        idx_work_order_assignee (assignee_id),
  CONSTRAINT fk_work_order_item     FOREIGN KEY (item_code)   REFERENCES item_change (create_key),
  CONSTRAINT fk_work_order_user     FOREIGN KEY (user_id)     REFERENCES app_user (id),
  CONSTRAINT fk_work_order_assignee FOREIGN KEY (assignee_id) REFERENCES app_user (id),
  CONSTRAINT ck_work_order_wo_id    CHECK (wo_id REGEXP '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'),
  CONSTRAINT ck_work_order_action   CHECK (action IN ('create', 'update', 'close')),
  CONSTRAINT ck_work_order_severity CHECK (severity IS NULL OR severity IN ('normal', 'urgent', 'critical')),
  CONSTRAINT ck_work_order_title    CHECK (title IS NULL OR CHAR_LENGTH(TRIM(title)) > 0),
  CONSTRAINT ck_work_order_create   CHECK (action <> 'create' OR (title IS NOT NULL AND severity IS NOT NULL AND assignee_id IS NOT NULL)),
  CONSTRAINT ck_work_order_item     CHECK (action = 'create' OR item_code IS NULL),
  CONSTRAINT ck_work_order_close    CHECK (action <> 'close' OR (title IS NULL AND severity IS NULL AND deadline IS NULL AND assignee_id IS NULL)),
  CONSTRAINT ck_work_order_attach   CHECK (attachments IS NULL OR (JSON_VALID(attachments) AND JSON_TYPE(attachments) = 'ARRAY')),
  CONSTRAINT ck_work_order_summary  CHECK (action = 'create' OR (summary IS NOT NULL AND CHAR_LENGTH(TRIM(summary)) > 0))
) ENGINE = InnoDB;
