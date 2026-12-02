"""成岩相识别算法。

用途：根据储层与测井特征识别成岩相类别。
类型：储层表征 / 多分类。
核心模型：随机森林、SVM 及重采样辅助流程。
输出：成岩相分类结果。
"""

## 随机森林进行成岩相分析
import os.path
from typing import Dict, Any, List

import numpy as np
import pandas as pd
from sklearn.ensemble import RandomForestClassifier
from sklearn.preprocessing import StandardScaler, LabelEncoder
from sklearn.metrics import accuracy_score
import uuid
from scipy.stats import randint, uniform, loguniform
from sklearn.model_selection import RandomizedSearchCV, train_test_split
from sklearn.svm import SVC
import joblib
from sklearn.neighbors import NearestNeighbors
from scipy.stats import dirichlet

from .support import KldException, Model, ModelService, TextToNumber, get_config, kld, sse_manager


class RWDLS:
    def __init__(self, k_neighbors=5, n_shadow=2, b_points=3,
                 target_min_count=100, small_threshold=10,
                 random_state=42):
        self.k = k_neighbors
        self.n_shadow = n_shadow
        self.b_points = b_points
        self.target_min_count = target_min_count
        self.small_threshold = small_threshold
        self.random_state = random_state
        np.random.seed(random_state)

    def _relative_density(self, X):
        """基于逆距离的相对密度"""
        n_neighbors = min(self.k + 1, len(X))
        if n_neighbors <= 1:
            return np.ones(len(X)) / len(X)
        nbrs = NearestNeighbors(n_neighbors=n_neighbors).fit(X)
        distances, _ = nbrs.kneighbors(X)
        distances = distances[:, 1:]
        inv = 1.0 / (distances + 1e-8)
        local_density = np.sum(inv, axis=1)
        return local_density / np.sum(local_density)

    def _generate_shadow_samples(self, X):
        """影子样本：高斯扰动"""
        shadows = []
        for x in X:
            stds = np.std(X, axis=0, ddof=1)
            for _ in range(self.n_shadow):
                noise = np.random.normal(0, 0.1, size=X.shape[1]) * (stds + 1e-8)
                shadows.append(x + noise)
        return np.array(shadows)

    def _generate_new_samples(self, candidate_pool, n_samples, X_all, y_all, cls):
        """凸组合 + 邻域一致性检查"""
        synthetic_samples = []
        max_trials = n_samples * 10  # 避免死循环
        trials = 0
        while len(synthetic_samples) < n_samples and trials < max_trials:
            trials += 1
            b = min(self.b_points, len(candidate_pool))
            idx = np.random.choice(len(candidate_pool), size=b, replace=(b < self.b_points))
            points = candidate_pool[idx]
            alpha = dirichlet([1] * b).rvs()[0]
            v = np.dot(alpha, points)

            # 全量邻域一致性检查
            k_neighbors = min(self.k, len(X_all) - 1)
            if k_neighbors < 1:
                synthetic_samples.append(v)
                continue
            nbrs_all = NearestNeighbors(n_neighbors=k_neighbors).fit(X_all)
            _, idx_all = nbrs_all.kneighbors([v])
            neighbor_labels = y_all[idx_all[0]]
            if np.mean(neighbor_labels == cls) >= 0.5:
                synthetic_samples.append(v)
        return np.array(synthetic_samples)

    def fit_resample(self, X, y):
        X = np.asarray(X)
        y = np.asarray(y)

        classes, counts = np.unique(y, return_counts=True)
        X_resampled, y_resampled, flags = [X], [y], [np.ones(len(y), dtype=int)]  # is_original=1

        for cls, count in zip(classes, counts):
            if count == 1:  # 如果类别的样本数为 1，则跳过扩充
                print(f"类别 {cls} 的样本数为 1，跳过扩充。")
                continue

            if count < self.target_min_count:
                n_to_sample = self.target_min_count - count
                X_class = X[y == cls]

                # Step0: 极小类预扩充
                if len(X_class) < self.small_threshold:
                    n_needed = self.small_threshold - len(X_class)
                    stds = np.std(X_class, axis=0, ddof=1)
                    noise = np.random.normal(0, 0.05, size=(n_needed, X_class.shape[1])) * (stds + 1e-8)
                    extra = X_class[np.random.choice(len(X_class), n_needed, replace=True)] + noise
                    X_class = np.vstack([X_class, extra])

                # Step1: 相对密度筛选
                rd = self._relative_density(X_class)
                X_filtered = X_class[rd >= np.median(rd)]

                # Step2: 影子样本
                shadow_samples = self._generate_shadow_samples(X_filtered)

                # Step3: 候选池
                candidate_pool = np.vstack([X_filtered, shadow_samples])

                # Step4: 新样本生成（带邻域检查）
                new_samples = self._generate_new_samples(candidate_pool, n_to_sample, X, y, cls)

                if len(new_samples) > 0:
                    X_resampled.append(new_samples)
                    y_resampled.append(np.array([cls] * len(new_samples)))
                    flags.append(np.zeros(len(new_samples), dtype=int))  # is_original=0

        return np.vstack(X_resampled), np.hstack(y_resampled), np.hstack(flags)

class DiageneticFaciesRF(object):
    def __init__(self,user_id):
        self.user_id = user_id
        self.x_scaler_suffix='_x_scaler'
        self.y_scaler_suffix='_y_scaler'
        self.target_count=530
        self.test_size=0.2
        self.random_state=42
        self.rwdls = RWDLS(k_neighbors=5, n_shadow=2, b_points=3, target_min_count=self.target_count)

    def __sample_replenishment__(self,data):
        category_unique=data.iloc[:,-1].value_counts()

        sampling_strategy = {lith: self.target_count for lith, count in category_unique.items() if count < self.target_count}
        # 保留样本数大于等于100的岩性类别
        for lith, count in category_unique.items():
            if count >= self.target_count:
                sampling_strategy[lith] = count

        x=data.iloc[:,:-1]
        y=data.iloc[:,-1]

        # 标准化特征
        scaler = StandardScaler()
        x_scaled = scaler.fit_transform(x)

        # smote = SMOTE(sampling_strategy=sampling_strategy, random_state=42, k_neighbors=5)
        # x_resampled, y_resampled = smote.fit_resample(x_scaled, y)
        # 使用RWDLS进行样本扩充
        x_resampled, y_resampled, flags = self.rwdls.fit_resample(x_scaled, y)

        # 反标准化
        x_resampled = scaler.inverse_transform(x_resampled)

        # 创建新的DataFrame
        resampled_df = pd.concat((pd.DataFrame(x_resampled), pd.DataFrame(y_resampled)), axis=1)
        resampled_df.columns=data.columns

        return resampled_df


    def __rf_train__(self,x_train,y_train):
        n_samples, n_features = x_train.shape
        max_features_dist = uniform(0.5, 0.5)  # 0.5~1.0

        # 根据样本量设置参数连续区间
        if n_samples < 1000:
            n_estimators_dist = randint(50, 150)
            max_depth_dist = randint(3, 10)
            min_samples_split_dist = randint(2, 5)
            min_samples_leaf_dist = randint(1, 5)
        elif n_samples <= 5000:
            n_estimators_dist = randint(50, 300)
            max_depth_dist = randint(3, 20)
            min_samples_split_dist = randint(2, 10)
            min_samples_leaf_dist = randint(1, 10)
        else:
            n_estimators_dist = randint(50, 600)
            max_depth_dist = randint(3, 30)
            min_samples_split_dist = randint(2, 20)
            min_samples_leaf_dist = randint(1, 20)

        param_distributions = {
            'n_estimators': n_estimators_dist,
            'max_depth': max_depth_dist,
            'min_samples_split': min_samples_split_dist,
            'min_samples_leaf': min_samples_leaf_dist,
            'max_features': max_features_dist
        }

        print("随机搜索参数区间:")
        for k, v in param_distributions.items():
            print(f"{k}: {v}")

        rf = RandomForestClassifier(random_state=42)
        random_search = RandomizedSearchCV(
            estimator=rf,
            param_distributions=param_distributions,
            n_iter=100,  # 随机采样100组参数
            cv=3,
            scoring='accuracy',
            n_jobs=2,
            random_state=42,
            verbose=1
        )
        random_search.fit(x_train, y_train)

        return random_search

    def __svm_train__(self,x_train,y_train):
        n_samples, n_features = x_train.shape
        n_classes = len(np.unique(y_train))

        # --- 样本小于1000 ---
        if n_samples < 1000:
            print("样本量较小（<1000），搜索较窄区间以避免过拟合")
            param_dist = {
                'C': loguniform(1e-2, 1e2),
                'gamma': loguniform(1e-3, 1e0),
                'kernel': ['rbf', 'poly'],
                'degree': [2, 3, 4]
            }
            cv_folds = 3

        # --- 样本介于1000到5000 ---
        elif n_samples <= 5000:
            print("中等样本量（1000–5000），适度扩展参数区间")
            param_dist = {
                'C': loguniform(1e-2, 1e3),
                'gamma': loguniform(1e-4, 1e0),
                'kernel': ['rbf', 'poly'],
                'degree': [2, 3, 4]
            }
            cv_folds = 4

        # --- 样本大于5000 ---
        else:
            print("样本量较大（>5000），扩大搜索范围并使用更多折数")
            param_dist = {
                'C': loguniform(1e-3, 1e4),
                'gamma': loguniform(1e-5, 1e-1),
                'kernel': ['rbf', 'poly'],
                'degree': [2, 3, 4]
            }
            cv_folds = 5

        # --- 若类别较多（>5），进一步扩展C区间 ---
        if n_classes > 5:
            print("多类别任务（>5类），适当增加惩罚系数上限范围")
            param_dist['C'] = loguniform(1e-2, 1e4)

        svm = SVC(random_state=42)

        random_search = RandomizedSearchCV(
            estimator=svm,
            param_distributions=param_dist,
            n_iter=100,  # 随机采样100组参数（可调）
            cv=cv_folds,
            scoring='accuracy',
            n_jobs=-1,
            random_state=42,
            verbose=1
        )

        random_search.fit(x_train, y_train)
        return random_search

    ## 训练集和测试集的结构需要一致
    # 第一列为深度数据，最后一列为Y值
    def train(self,model:Model,model_logging_infos, model_train_wells:List, train_list,model_type):
        self.model_name= f'{self.user_id}_DF_{uuid.uuid4()}'
        self.x_scaler_name=f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name=f'{self.model_name}{self.y_scaler_suffix}'
        self.model=model
        self.model_logging_infos=model_logging_infos

        resampled_df = self.__sample_replenishment__(train_list.iloc[:,1:])

        # 组合数据
        x_train=resampled_df.iloc[:,:-1].values

        unique_classes = np.unique(resampled_df.iloc[:, -1].values)
        num_classes = len(unique_classes)

        textToNumber = TextToNumber()
        # 用所有类型生成模型
        textToNumber.convert(unique_classes, self.y_scaler_name)
        y_train = textToNumber.convert(resampled_df.iloc[:, -1], self.y_scaler_name)

        x_scaler=StandardScaler()
        x_train_scaled=x_scaler.fit_transform(x_train)

        #  切分
        x_train_raw, x_test_raw, y_train_raw, y_test_raw = train_test_split(
            x_train_scaled,y_train, test_size=self.test_size, random_state=self.random_state, stratify=y_train
        )

        rf_random_search=self.__rf_train__(x_train_raw,y_train_raw)

        best_rf = rf_random_search.best_estimator_

        # 在测试集上预测
        y_validation_pred = best_rf.predict(x_test_raw)
        accuracy = accuracy_score(y_test_raw, y_validation_pred)

        svm_random_search = self.__svm_train__(x_train_raw,y_train_raw)
        best_svm = svm_random_search.best_estimator_
        y_validation_pred_svm = best_svm.predict(x_test_raw)
        accuracy_svm=accuracy_score(y_test_raw, y_validation_pred_svm)
        accuracy_result=0

        cfg=get_config()

        if(accuracy_svm>=accuracy):
            joblib.dump(best_svm, os.path.join(cfg.model.path, self.model_name))
            accuracy_result=accuracy_svm
        else:
            joblib.dump(best_rf, os.path.join(cfg.model.path, self.model_name))
            accuracy_result=accuracy

        joblib.dump(x_scaler, os.path.join(cfg.model.path,self.x_scaler_name))

        self.model.score = accuracy_result
        self.model.model_code=self.model_name
        self.model.evaluation_metric="accuracy"
        model_id = ModelService.create(self.model, self.model_logging_infos,model_train_wells)

        model_result: Dict[str, Any] = {
            "model_id": model_id,
            "model_name":self.model.model_name,
            "evaluation_metric":"accuracy",
            "score": accuracy_result,
            'model_type': model_type
        }

        sse_manager.send_to_user_sync(self.user_id, model_result, "model_train_result")

        return self.model_name,accuracy_result

    def predict(self, model_id,df):
        model_entity = ModelService.query_by_id(model_id)

        if model_entity is None:
            e = KldException("模型对象不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound.value)
            raise e
        # model_entity.model_code
        self.model_name= model_entity.model_code
        self.x_scaler_name=f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name=f'{self.model_name}{self.y_scaler_suffix}'

        cfg=get_config()
        model_path=os.path.join(cfg.model.path,self.model_name)
        if not os.path.exists(model_path):
            e=KldException("模型不存在，请确认模型id是否正确",kld.ErrorCode.ResourceNotFound)
            raise e
        x_scaler_id=f'{cfg.model.path}/{self.x_scaler_name}'
        if not os.path.exists(x_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        y_scaler_id=f'{cfg.model.path}/{self.y_scaler_name}'
        if not os.path.exists(y_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        x_scaler_fit = joblib.load(x_scaler_id)
        y_scaler_fit = joblib.load(y_scaler_id)
        model=joblib.load(model_path)
        x_dataset_data = x_scaler_fit.transform(df.iloc[:, 1:])

        y_pred = model.predict(x_dataset_data)
        y_result=y_scaler_fit.inverse_transform(y_pred)
        df_result=pd.concat([df.iloc[:,0].reset_index(drop=True),pd.DataFrame(y_result,columns=[model_entity.target_logging])],axis=1)

        return df_result


